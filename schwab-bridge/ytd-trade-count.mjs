// Read-only Schwab transaction counts; independent of the Orders API lookback.
const validId = value => value != null && String(value).trim() !== "";

export function ytdWindows(now = new Date()) {
  const year = now.getFullYear();
  const windows = [];
  for (let month = 0; month <= now.getMonth(); month++) {
    const start = new Date(year, month, 1);
    const end = new Date(Math.min(now.getTime(), new Date(year, month + 1, 1).getTime() - 1));
    windows.push({ month: String(year) + "-" + String(month + 1).padStart(2, "0"), start, end });
  }
  return windows;
}

export async function collectYtdTradeCounts({ accounts, traderGet, now = new Date(), pause = async () => {} }) {
  if (!Array.isArray(accounts) || !accounts.length) throw new Error("No authorized Schwab accounts found.");
  const windows = ytdWindows(now);
  const months = [];
  const seen = new Set();
  const orders = new Set();
  let transactions = 0, missingActivityIds = 0, missingOrderIds = 0;
  let earliest = null, latest = null, failures = 0, outsideWindow = 0, missingDates = 0;
  for (const window of windows) {
    const row = { month: window.month, transactions: 0, failedAccounts: 0 };
    for (const account of accounts) {
      if (!account.hashValue) throw new Error("Authorized account is missing a hash.");
      const params = new URLSearchParams({
        startDate: window.start.toISOString(), endDate: window.end.toISOString(), types: "TRADE",
      });
      let payload;
      try {
        payload = await traderGet("/accounts/" + encodeURIComponent(account.hashValue) + "/transactions?" + params);
        if (!Array.isArray(payload)) throw new Error("Unexpected transaction response.");
      } catch {
        failures++;
        row.failedAccounts++;
        await pause();
        continue;
      }
      for (const tx of payload) {
        if (tx?.type && tx.type !== "TRADE") continue;
        const rawDate = tx?.time || tx?.tradeDate;
        const timestamp = typeof rawDate === "string" && /^\d{4}-\d{2}-\d{2}$/.test(rawDate)
          ? new Date(rawDate + "T00:00:00").getTime() : Date.parse(rawDate);
        if (!Number.isFinite(timestamp)) { missingDates++; continue; }
        if (timestamp < window.start.getTime() || timestamp > window.end.getTime()) {
          outsideWindow++;
          continue;
        }
        if (validId(tx.activityId)) {
          const key = account.hashValue + ":" + String(tx.activityId);
          if (seen.has(key)) continue;
          seen.add(key);
        } else missingActivityIds++;
        if (validId(tx.orderId)) orders.add(account.hashValue + ":" + String(tx.orderId));
        else missingOrderIds++;
        transactions++;
        row.transactions++;
        earliest = earliest === null ? timestamp : Math.min(earliest, timestamp);
        latest = latest === null ? timestamp : Math.max(latest, timestamp);
      }
      await pause();
    }
    months.push(row);
  }
  return {
    year: now.getFullYear(), asOf: now.toISOString(), timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
    accounts: accounts.length, transactions, uniqueOrders: orders.size, months,
    earliest: earliest === null ? null : new Date(earliest).toISOString(),
    latest: latest === null ? null : new Date(latest).toISOString(),
    failures, missingActivityIds, missingOrderIds, outsideWindow, missingDates,
    requestedWindows: windows.length * accounts.length,
  };
}

export function printYtdTradeCounts(stats, { compact = false } = {}) {
  const { year, transactions, uniqueOrders, failures, missingActivityIds, missingOrderIds, missingDates, outsideWindow } = stats;
  console.log("Schwab " + year + " YTD — TRADE transactions returned: " + transactions.toLocaleString("en-US"));
  console.log("  Unique reported executed order IDs: " + uniqueOrders.toLocaleString("en-US") + (missingOrderIds ? " (lower bound; " + missingOrderIds + " records missing order IDs)" : ""));
  console.log("  As of " + stats.asOf + "; calendar zone " + stats.timeZone + "; " + stats.accounts + " authorized account(s).");
  console.log("  Monthly requests succeeded: " + (stats.requestedWindows - failures) + "/" + stats.requestedWindows + "; broker history completeness unverified.");
  if (failures || missingActivityIds || missingDates || outsideWindow) {
    console.log("  WARNING — failed requests: " + failures + "; records without activity ID: " + missingActivityIds + "; invalid dates skipped: " + missingDates + "; outside requested window skipped: " + outsideWindow + ".");
  }
  if (!compact) {
    for (const month of stats.months) console.log("  " + month.month + ": " + month.transactions + (month.failedAccounts ? " (partial)" : ""));
    console.log("  Earliest returned: " + (stats.earliest || "none"));
    console.log("  Latest returned:   " + (stats.latest || "none"));
  } else {
    console.log("  Monthly counts: " + stats.months.map(m => m.month + "=" + m.transactions + (m.failedAccounts ? "*" : "")).join("  "));
  }
  console.log("  Counts are not completed flat-to-flat round trips; zero-record months may indicate missing history.");
}
