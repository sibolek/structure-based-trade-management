from __future__ import annotations

import argparse
from datetime import datetime, timedelta, timezone
import math
import os
import subprocess
import threading
from zoneinfo import ZoneInfo
from schwab import auth

# ==========================================
# SESSION & CREDENTIALS CONFIGURATION
# ==========================================
APP_KEY = os.environ["SCHWAB_CLIENT_ID"]
APP_SECRET = os.environ["SCHWAB_CLIENT_SECRET"]
CALLBACK_URL = os.environ.get("SCHWAB_CALLBACK_URL", "https://127.0.0.1:8182")
TOKEN_PATH = os.environ.get("SCHWAB_TOKEN_PATH", "./.schwab-py-token.json")

# ==========================================
# TRADING & TESTING CONFIGURATION
# ==========================================
DEFAULT_SYMBOL = "OMH"
PROMPT_FOR_SYMBOL = False          # False = instant execution on DEFAULT_SYMBOL (or --symbol)
NEED_EXTENDED_HOURS = False        # True if trading pre-market / after-hours candles
DEBUG_CANDLES = True               # True = prints prior bars in ET

# --- Replay / Dry-Run Controls ---
DRY_RUN = True                     # True = log/notify only (no live order sent to Schwab)
REPLAY_MODE = True                 # True = anchor to REPLAY_ANCHOR_ISO instead of live "now"
REPLAY_ANCHOR_ISO = "2026-11-27T07:44:00-07:00"  # 7:43 AM MT = 09:43 AM EST
ET_TZ = ZoneInfo("America/New_York")

# --- Risk & Order Parameters ---
MAX_DOLLAR_RISK = 100.00           # Fixed dollar risk per trade (1R)
TICK_SIZE = 0.01                   # $0.01 for equities
LIMIT_SLIPPAGE_TICKS = 2           # Entry limit = entry stop + 2 ticks
SESSION = "NORMAL"                 # "NORMAL" or "SEAMLESS"
DURATION = "DAY"                   # "DAY" or "GOOD_TILL_CANCEL"

# Initialize client using existing session credentials and token file
client = auth.easy_client(
    api_key=APP_KEY,
    app_secret=APP_SECRET,
    callback_url=CALLBACK_URL,
    token_path=TOKEN_PATH,
)
account_hash = client.get_account_numbers().json()[0]["hashValue"]


def round_tick(price: float) -> float:
    return round(round(price / TICK_SIZE) * TICK_SIZE, 2)


def notify_macos(title: str, message: str):
    safe_msg = message.replace('"', '\\"')
    safe_title = title.replace('"', '\\"')
    subprocess.run([
        "osascript", "-e",
        f'display notification "{safe_msg}" with title "{safe_title}"'
    ])


def ask_symbol_macos(default_sym: str) -> str | None:
    applescript = f'''
    display dialog "Symbol for previous completed candle:" ¬
        default answer "{default_sym}" ¬
        with title "Micro-Pullback Auto 2R" ¬
        buttons {{"Cancel", "Execute"}} default button "Execute"
    text returned of result
    '''
    proc = subprocess.run(["osascript", "-e", applescript], capture_output=True, text=True)
    if proc.returncode != 0:
        return None
    sym = proc.stdout.strip().upper()
    return sym or None


def get_anchor_utc(anchor_override: str | None = None) -> datetime:
    """Returns either the historical replay timestamp or current UTC time."""
    if REPLAY_MODE or anchor_override:
        iso_str = anchor_override or REPLAY_ANCHOR_ISO
        dt = datetime.fromisoformat(iso_str)
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=ET_TZ)
        return dt.astimezone(timezone.utc)
    return datetime.now(timezone.utc)


def get_previous_completed_candle(
    symbol: str, anchor_override: str | None = None
) -> tuple[dict, datetime]:
    """
    Fetches 1-min candles and filters locally to find the last bar
    whose start timestamp is strictly before anchor_time.
    """
    anchor_time = get_anchor_utc(anchor_override)
    start_time = anchor_time - timedelta(days=1)

    resp = client.get_price_history_every_minute(
        symbol,
        start_datetime=start_time,
        end_datetime=anchor_time,
        need_extended_hours_data=NEED_EXTENDED_HOURS,
    )
    resp.raise_for_status()
    candles = resp.json().get("candles", [])

    anchor_ms = int(anchor_time.timestamp() * 1000)

    # Filter strictly to bars starting before anchor_time
    # (e.g., if anchor is 09:43:00 ET, the 09:42:00 ET bar closed at 09:43:00 ET)
    prior_bars = [c for c in candles if c["datetime"] < anchor_ms]

    if not prior_bars:
        raise ValueError(
            f"No completed 1-min candles found for {symbol} prior to "
            f"{anchor_time.astimezone(ET_TZ).strftime('%Y-%m-%d %H:%M %Z')}."
        )

    if DEBUG_CANDLES:
        for bar in prior_bars[-3:]:
            bar_et = datetime.fromtimestamp(bar["datetime"] / 1000, tz=ET_TZ).strftime(
                "%Y-%m-%d %H:%M %Z"
            )
            print(
                f"[DEBUG bar] {bar_et} | "
                f"O:{bar['open']} H:{bar['high']} L:{bar['low']} C:{bar['close']} V:{bar.get('volume', 0)}"
            )

    return prior_bars[-1], anchor_time


def execute_from_schwab_candle(symbol: str, anchor_override: str | None = None):
    symbol = symbol.upper().strip()

    try:
        candle, anchor_time = get_previous_completed_candle(symbol, anchor_override)
        candle_high = float(candle["high"])
        candle_low = float(candle["low"])
        candle_et = datetime.fromtimestamp(candle["datetime"] / 1000, tz=ET_TZ).strftime("%H:%M %Z")

        entry_stop = round_tick(candle_high + TICK_SIZE)
        entry_limit = round_tick(entry_stop + (LIMIT_SLIPPAGE_TICKS * TICK_SIZE))
        stop_loss = round_tick(candle_low - TICK_SIZE)

        risk_per_share = round_tick(entry_stop - stop_loss)
        if risk_per_share <= 0:
            notify_macos("Order Aborted", f"{symbol}: Invalid range (H={candle_high}, L={candle_low})")
            return

        take_profit = round_tick(entry_stop + (2.0 * risk_per_share))
        quantity = math.floor(MAX_DOLLAR_RISK / risk_per_share)

        if quantity < 1:
            notify_macos(
                "Order Aborted",
                f"{symbol}: Risk/sh ${risk_per_share:.2f} > ${MAX_DOLLAR_RISK:.2f} max risk",
            )
            return

        is_replay = REPLAY_MODE or bool(anchor_override)
        mode_tag = (
            f"REPLAY@{anchor_time.astimezone(ET_TZ).strftime('%Y-%m-%d %H:%M %Z')}"
            if is_replay
            else "LIVE"
        )
        summary = (
            f"[{mode_tag}] {symbol} x{quantity} | Bar({candle_et}) H/L: {candle_high}/{candle_low} | "
            f"Buy Stop-Lmt: {entry_stop}/{entry_limit} | SL: {stop_loss} | TP: {take_profit}"
        )

        if DRY_RUN:
            print(f"[DRY RUN] {summary}")
            notify_macos("Dry Run (No Order Sent)", summary)
            return

        order_payload = {
            "orderType": "STOP_LIMIT",
            "session": SESSION,
            "duration": DURATION,
            "stopPrice": entry_stop,
            "price": entry_limit,
            "orderStrategyType": "TRIGGER",
            "orderLegCollection": [
                {
                    "instruction": "BUY",
                    "quantity": quantity,
                    "instrument": {
                        "symbol": symbol,
                        "assetType": "EQUITY",
                    },
                }
            ],
            "childOrderStrategies": [
                {
                    "orderStrategyType": "OCO",
                    "childOrderStrategies": [
                        {
                            "orderType": "LIMIT",
                            "session": SESSION,
                            "price": take_profit,
                            "duration": DURATION,
                            "orderStrategyType": "SINGLE",
                            "orderLegCollection": [
                                {
                                    "instruction": "SELL",
                                    "quantity": quantity,
                                    "instrument": {
                                        "symbol": symbol,
                                        "assetType": "EQUITY",
                                    },
                                }
                            ],
                        },
                        {
                            "orderType": "STOP",
                            "session": SESSION,
                            "stopPrice": stop_loss,
                            "duration": DURATION,
                            "orderStrategyType": "SINGLE",
                            "orderLegCollection": [
                                {
                                    "instruction": "SELL",
                                    "quantity": quantity,
                                    "instrument": {
                                        "symbol": symbol,
                                        "assetType": "EQUITY",
                                    },
                                }
                            ],
                        },
                    ],
                }
            ],
        }

        resp = client.place_order(account_hash, order_payload)
        if resp.status_code in (200, 201):
            print(f"[SENT] {summary}")
            notify_macos("Schwab 2R OCO Sent", summary)
        else:
            err = f"HTTP {resp.status_code}: {resp.text}"
            print(f"[ERROR] {err}")
            notify_macos("Schwab Order Failed", err[:120])

    except Exception as exc:
        print(f"[ERROR] {exc}")
        notify_macos("Schwab Error", str(exc)[:120])


def resolve_symbol(cli_symbol: str | None) -> str | None:
    if cli_symbol:
        return cli_symbol.upper().strip()
    if PROMPT_FOR_SYMBOL:
        return ask_symbol_macos(DEFAULT_SYMBOL)
    return DEFAULT_SYMBOL


def main():
    parser = argparse.ArgumentParser(description="Schwab Micro-Pullback 2R OCO Runner")
    parser.add_argument("--once", action="store_true", help="Run once immediately and exit")
    parser.add_argument("--symbol", type=str, help="Override symbol for this run")
    parser.add_argument(
        "--anchor",
        type=str,
        help="Override replay ISO timestamp (e.g. 2026-11-27T07:43:00-07:00)",
    )
    args = parser.parse_args()

    if args.once:
        sym = resolve_symbol(args.symbol)
        if sym:
            execute_from_schwab_candle(sym, args.anchor)
        return

    from pynput import keyboard

    def on_hotkey():
        def worker():
            sym = resolve_symbol(args.symbol)
            if sym:
                execute_from_schwab_candle(sym, args.anchor)

        threading.Thread(target=worker, daemon=True).start()

    run_mode = "REPLAY" if (REPLAY_MODE or args.anchor) else "LIVE"
    order_mode = "DRY_RUN" if DRY_RUN else "LIVE_ORDERS"
    active_sym = (args.symbol or DEFAULT_SYMBOL).upper()
    print(f"Active [{run_mode} | {order_mode} | {active_sym}]. Press Cmd + Shift + B.")
    with keyboard.GlobalHotKeys({"<cmd>+<shift>+b": on_hotkey}) as listener:
        listener.join()


if __name__ == "__main__":
    main()
EOF
