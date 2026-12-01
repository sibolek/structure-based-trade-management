import test from "node:test";
import assert from "node:assert/strict";
import { ytdWindows, collectYtdTradeCounts } from "../schwab-bridge/ytd-trade-count.mjs";

test("YTD windows start January 1, are contiguous, and stop at now", () => {
  const now = new Date(2026, 2, 15, 12);
  const windows = ytdWindows(now);
  assert.equal(windows.length, 3);
  assert.equal(windows[0].start.getTime(), new Date(2026, 0, 1).getTime());
  assert.equal(windows[0].end.getTime() + 1, windows[1].start.getTime());
  assert.equal(windows[2].end.getTime(), now.getTime());
});

test("counts transactions separately from account-scoped unique order IDs", async () => {
  const now = new Date(2026, 1, 12, 12);
  const accounts = [{ hashValue: "a" }, { hashValue: "b" }];
  const calls = [];
  const result = await collectYtdTradeCounts({
    accounts, now, traderGet: async path => {
      calls.push(path);
      const params = new URLSearchParams(path.split("?")[1]);
      assert.equal(params.get("types"), "TRADE");
      const time = new Date(Date.parse(params.get("startDate")) + 60_000).toISOString();
      if (new Date(time).getMonth() === 1) return [];
      return [
        { activityId: 1, orderId: 9, time, type: "TRADE" },
        { activityId: 1, orderId: 9, time, type: "TRADE" },
        { activityId: 2, orderId: 9, time, type: "TRADE" },
        { activityId: 3, orderId: 10, time, type: "DIVIDEND_OR_INTEREST" },
      ];
    },
  });
  assert.equal(calls.length, 4);
  assert.equal(result.transactions, 4);
  assert.equal(result.uniqueOrders, 2);
  assert.equal(result.months[1].transactions, 0);
  assert.equal(result.failures, 0);
});

test("failed months and unverifiable IDs and dates remain visible", async () => {
  const now = new Date(2026, 1, 12, 12);
  const result = await collectYtdTradeCounts({
    accounts: [{ hashValue: "a" }], now,
    traderGet: async path => {
      const params = new URLSearchParams(path.split("?")[1]);
      const time = params.get("startDate");
      if (new Date(time).getMonth() === 1) throw Error("mock failure");
      return [
        { time, type: "TRADE" },
        { activityId: 4, orderId: 10, time: "invalid" },
        { activityId: 5, orderId: 10, time: new Date(2025, 1, 1).toISOString() },
      ];
    },
  });
  assert.equal(result.transactions, 1);
  assert.equal(result.failures, 1);
  assert.equal(result.missingActivityIds, 1);
  assert.equal(result.missingOrderIds, 1);
  assert.equal(result.missingDates, 1);
  assert.equal(result.outsideWindow, 1);
  assert.equal(result.months[1].failedAccounts, 1);
});
