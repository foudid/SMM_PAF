# PAAF for TradingView

`PAAF.pine` is a Pine Script v6 strategy that uses the same rules as the NinjaTrader 8 PAAF chart test. Use it to try the signals on normal time-based charts (1 / 3 / 5 / 15 minutes…).

## Install

1. TradingView → **Pine Editor** → *Open* → *New strategy*, delete everything, paste the content of `PAAF.pine`.
2. **Save**, then **Add to chart**.
3. To see only the SMM candles, hide the normal candles: chart settings → *Symbol* → untick body / borders / wick.

## What matches NinjaTrader

- **SMM candles:** Heiken Ashi, the ATR(8) running average, the 1.3 × ATR trend switch, EMA 21, candle colour (*Trend*, *ProfitWave* or *CandleBody*). The white dot is the real close.
- **Patterns:** BUY, SELL, C-LONG and C-SHORT, with the same doji % and dot rules. Each has its own on/off input (= armed).
- **Filters:**
  - EMA (100 by default; long only above it, short only below it).
  - MACD 0-100 (10 / 14 / 6, lookback 50, long ≤ 10, short ≥ 90), using NinjaTrader's EMA seeding.
  - Time window, checked on the candle's **close** time in the chosen time zone (Europe/Zurich by default).
- **Confirmation candles 0-3:** a confirmation that fails cancels the signal.
- **Trades:**
  - Entry at the signal candle's close (`process_orders_on_close`).
  - Stop and target in ticks, one trade at a time.
  - **Reverse on opposite signal** works as in PAAF 1.8.
  - Trail: *Candles 1-4* or *Bollinger*, moved at each candle close, with a buffer in ticks.
- **Daily profit / loss ($ per session):** they also tighten the open trade's exit to the limit price. After a limit is hit, there are no new trades until the next session (the symbol's session, e.g. 18:00 New York for CME gold).
- **Labels:** signals that pass the filters show as solid labels; filtered signals are faded (they can be hidden). TradingView draws its own entry and exit arrows. Exits are named *Target*, *Stop*, *Trail*, *Daily profit* or *Daily loss*.

## What differs

- **The best stop / target differ.** Time candles are not Renko, so the signals change and the Renko settings (140/80, 180/260…) do not carry over. Re-tune for each timeframe.
- **Stop and target in the same candle:** NinjaTrader's chart test counts the stop first. TradingView guesses the price path from the open. The *Bar Magnifier* option (strategy settings → Properties, paid plans) uses lower-timeframe data and is more accurate.
- **Commission:** set to **$0.75 per contract per side** (≈ $1.50 round trip). The NinjaTrader optimizer shows results before fees. Change it in *Properties*.
- **Reversals:** in the TradingView trade list, a trade closed by a reversal shows the new signal's name as its exit.
- **Data:** CME futures (`MGC1!`, `GC1!`, `MNQ1!`) are fine for backtests. Live CME data on TradingView is a paid add-on. `XAUUSD` is a CFD feed and gives different candles.

## Use

Open the **Strategy Tester** for net profit, win %, profit factor, drawdown and the **List of trades**. The list can be exported as CSV and sent to Claude, like the PAAF optimizer exports.
