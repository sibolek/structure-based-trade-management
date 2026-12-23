# Liquidity Shift: "Fill | Move | Gone" SuperDOM column

Build **2026-12-22.3**, December 22, 2026. Class `LiquidityShiftColumn`, file `LiquidityShift.cs`.

**Status: experimental.** This build is the version installed in NinjaTrader 8 (confirmed December 22, 2026). So far the column has run only on an overnight ES demo session. The column has not been tested during regular trading hours, and its settings have not been tuned on real ES data.

It is read-only, submits no orders, and is independent of the ExecutionOS Pulling/Stacking columns.

## What it shows

Pulling/Stacking shows the same minus whether size was bought, cancelled, or moved to a better price. This column splits every reduction in resting size into three causes:

| Part | Meaning |
|---|---|
| **Fill** | The size traded. |
| **Move** | The size left, and the same size appeared at another price on the same side almost at once. ▲ and ▼ show where it went; + shows where it landed. |
| **Gone** | Neither: cancelled, or moved somewhere the column could not match. |

The top and bottom rows total the offers and the bids. `~n` is a chance control: how many contracts the same rule matches at a deliberately wrong time. Read a side only when its moves clearly beat `~`.

A move is an inference from equal size and timing. Depth data is anonymous, so it is never confirmation that the same trader moved an order.

## Settings

All defaults are starting points chosen by judgment.

| Setting | Default |
|---|---|
| Rolling window | 10 seconds |
| Move match | 5 ms |
| Fill match | 250 ms |
| Maximum move | 8 ticks (range 1 to 40) |
| Minimum move size | 2 |
| Exact size only | On |

Click the column header to clear the totals.

## Known limitations

- **Summary totals include levels far from price,** and an order that leaves and returns counts twice. One distant order can outweigh everything near the market. Trust the cells near price over the totals.
- **Each row shows only the side it is on now.** Offers bought on the way up disappear from view once those rows become bids, so buying in a rising market is understated.
- **A cell shows only the larger of leaving or arriving,** and combines mixed directions under the larger group's arrow.
- **`~` is not a ceiling.** In simulation at the busiest rate with no real moves, the defaults matched 2,572 contracts against a `~` of 2,446.

## Install or update

1. Go flat first, because compiling reloads custom columns.
2. In the NinjaScript Editor, paste the whole file over the existing script. It was first saved there as **LQS**. Do not add a second file defining the same class.
3. Compile with F5, then remove the column from the SuperDOM and add **Fill | Move | Gone** again.

## Tests

The tests run against stand-ins for NinjaTrader's types, not NinjaTrader itself. They are stored as `.cs.txt` so NinjaTrader does not compile them. With Mono, from `ninjatrader/SuperDomColumns`:

```sh
T=tests/liquidity-shift
mcs -out:/tmp/logic.exe LiquidityShift.cs $T/api-shape-stubs.cs.txt $T/logic-tests.cs.txt && mono /tmp/logic.exe
mcs -out:/tmp/smoke.exe LiquidityShift.cs $T/api-shape-stubs.cs.txt $T/render-smoke.cs.txt && mono /tmp/smoke.exe
```

Result for this build on December 22, 2026: 23 of 23 logic checks passed, and the end-to-end run completed without errors.

Simulated order flow, using the default settings:

| Pace | Real moves (up / down) | Found (up / down) | `~` |
|---|---|---|---|
| 10 | none | 0 / 2 | 4 |
| 10 | 498 / 118 | 389 / 94 | 8 |
| 50 | none | 40 / 34 | 137 |
| 50 | 2,592 / 516 | 1,952 / 390 | 142 |
| 200 | none | 656 / 598 | 1,376 |
| 200 | 9,932 / 2,110 | 6,348 / 1,890 | 1,887 |
| 600 | none | 1,390 / 1,182 | 2,446 |
| 600 | 9,932 / 2,110 | 4,731 / 2,178 | 3,386 |

The column is most useful at a quiet pace. As the pace rises, it finds fewer of the real moves and more coincidences. How these paces compare with live ES in regular hours has not been measured.
