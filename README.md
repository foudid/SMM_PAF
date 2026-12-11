# PAAF – SMM pattern auto-trader for NinjaTrader 8

PAAF watches the four SMM patterns on candle close and enters them through your ATM template, but only for the patterns you **arm** in its panel. It shows a live *chart test* telling you how each pattern would have done on the bars loaded on the chart, with your current filters, trail and ATM.

| File | Goes to | What it is |
|---|---|---|
| `Strategies/PAAF.cs` | `Documents\NinjaTrader 8\bin\Custom\Strategies\` | The strategy + right-side panel |
| `Indicators/PAAFMacd100.cs` | `Documents\NinjaTrader 8\bin\Custom\Indicators\` | **PAAF MACD 0-100** – shows exactly what the MACD filter sees |

Both files are needed (the strategy uses the indicator's MACD 0-100 maths).

## Install

1. Copy the two files into the folders above (or pull the repo and copy them).
2. NinjaTrader → New → NinjaScript Editor → press **F5** to compile.
3. On your Renko chart (e.g. MNQ ninZaRenko 200/50): right-click → Strategies → add **PAAF**.
   - Account, ATM template.
   - **03. SMM match**: same values as your *SMM - Main* indicator (defaults = Use Heiken Ashi ✓, candle colour *Trend* — your current settings).
   - Enable it. The panel appears on the right of the chart.
4. Optional: add the indicator **PAAF MACD 0-100** to panel 2. Keep its *Lookback (N)* equal to the strategy's *MACD 0-100 lookback* (default 50).

Keep your chart template (SMM - Main, Bollinger, EMAs, MACDs) as it is – PAAF calculates the SMM trend, Heiken Ashi and real-close dot itself with the same maths as SMM - Main v1.05.

## The four patterns (checked on candle close)

"Dot" = real close; candle = Heiken Ashi candle; colour = SMM trend colour.

| Pattern | Long | Short |
|---|---|---|
| **BUY / SELL** | trend colour flips bearish → bullish and the dot closes above the HA body | flips bullish → bearish, dot below the body |
| **C-LONG / C-SHORT** (continuation) | bullish candle whose HA body ≤ *Doji %* (20) of its range, dot above the body | bearish doji, dot below the body |

Every pattern is drawn on the chart. Patterns blocked by a filter are drawn **faded**; a pattern the strategy actually entered gets a white outline.

## Panel

Size: *10. Panel* → **Panel scale** (text and buttons) and **Panel width (px)** (default 300).

- **Header** – PAAF, account, total PnL (realized + open), unrealized, position.
- **Signals** – each button cycles **Off → Single → Repeat**. *Single* turns itself off after one entry; *Repeat* keeps trading the pattern until you switch it off.
- **Confirmation candles** – 0-3: after the pattern, wait for N more candles of the same colour with the dot on the right side of the body.
- **Reverse on opposite signal** – *Off* (default): while a trade is open, every new signal is skipped and the trade runs to its stop or target. *ON*: an armed signal in the **opposite** direction (that passes the filters and confirmation) closes the open trade at market and enters the new one with the ATM. A signal in the same direction is still skipped. The chart test and optimizer use the same switch (the trade is closed at the signal candle's close), and the optimizer CSV header says *Reverse on / off*. Start value: *02. Signals → Reverse on opposite signal at start*.
- **Filters**
  - **EMA**: long only if the candle closes above the EMA (100), short only below.
  - **MACD**: the MACD(10,14,6) *Avg* line rescaled 0-100 over the last N candles (100 = its highest, 0 = its lowest). Short only when ≥ 90, long only when ≤ 10, nothing in between. Live value shown under the buttons.
  - **TIME**: only trade between start and end time. Change **Start** / **End** directly in the panel with the −1h / −15 / +15 / +1h buttons (no need to disable the strategy). Times are in NinjaTrader's time zone (candle time); a window like 22:00 → 06:00 over midnight works.
- **Order** – ATM template list (entry is a market order on candle close, then the ATM manages it) and **FLATTEN**.
- **Trail stop** – Off / 1 / 2 / 3 / 4 candles / Bollinger. After each candle close the stop moves to the lowest low (long) or highest high (short) of the last N candles, or to the Bollinger middle band (SMA 15), plus the buffer. It only moves in your favour and waits if the new stop would be through the market. It also trails a manual position on the same account and instrument.
  **Use an ATM template without its own auto-trail / auto-breakeven when PAAF trails**, or they will fight.
- **Daily profit / loss** – set the daily profit target and loss limit directly in the panel (−100 / −25 / +25 / +100 $, 0 = off; also in *07. Daily profit / loss*).
  - Live: account realized + open PnL for the session; when hit: flatten this instrument, disarm everything, no new trades until the next session. Raising a limit while halted resumes trading if the new limit is no longer reached (re-arm the signals).
  - **Chart test and optimizer** use the same limits, the way live does: the open trade is closed at the price where the session's P&L (closed trades + that trade) reaches the target or the loss limit, then no more trades that session. So a day stops at about the target, not at the next full TP. The chart test shows how many sessions stopped at each limit.
- **Chart test** – rows BUY, SELL, **BUY+SELL** (Buy Long and Sell Short together, without the continuation patterns), C-LONG, C-SHORT, **C-L+C-S** (Continue Long and Continue Short together) and ALL (all 4 together); combined rows take one trade at a time. Trades, win %, net $, and profit factor for BUY+SELL, C-L+C-S and ALL. The optimizer's *Signals* button cycles through the same rows (C-L+C-S exports as `..._CLONG_CSHORT_...csv`). Uses the stop / target / quantity of the ATM picked in the panel (fallback values in *08. Chart test* if it cannot be read), your current filters, confirmation candles and trail. Re-runs on every candle and every button change.
  It is an approximation: entries at candle close; if stop and target are both inside one candle the stop counts; the ATM's own auto-breakeven / auto-trail are not simulated.
- **Optimizer** – finds the best stop / target for one chart-test row (default BUY+SELL; click the row button to change).
  - Tests every stop × target in the grid of *11. Optimizer* (default stop 20-200 step 10, target 20-600 step 20 = 570 combinations) with your current filters, confirmation candles, trail and quantity.
  - **Train / test split**: the best combinations are picked on the first 70% of the bars, then shown on the last 30% the optimizer never saw. Only combinations with at least 30 train trades and a profit are ranked. A combination whose *Test* line is red did not hold up – treat it as luck.
  - **Search** button: *stop / target* (the SL × TP grid, with the panel's daily limits) or *daily profit / loss* (keeps the chart test's SL / TP and tries every daily profit target 0–1500 $ step 50 × daily loss limit 0–1500 $ step 100, 0 = off; ranges in *11. Optimizer*). Daily cards also show on how many days the target / loss limit was hit. **Use** on a daily card sets the panel's daily limits, which also apply live.
  - **Rank** button (also *Net per $ of drawdown*): *Weakest PF of both parts* (default – the worse of the train and test profit factor, so a combination must work in both), *Total net*, *Train PF only* or *Test net*. Changing it re-ranks instantly, no new run.
  - **Hide test losers** (default ON): combinations whose test part lost money are not ranked.
  - The first card (orange) is always **your current chart-test SL / TP**, with its rank (e.g. "#12 of 210") or why it is not ranked.
  - **Best 5** are listed with trades, win %, profit factor, net and max drawdown for Train and Test. **Use** puts that stop / target into the chart test (your ATM is not changed – edit the ATM template to trade it); **Use ATM** goes back to the ATM values.
  - **Export CSV** writes every combination to `Documents\NinjaTrader 8\PAAF\` (separator `;`); **Open folder** opens it. Bring the file to Claude to discuss the results.
- **Trades (one ATM, every trade)** – a separate section; the optimizer is not changed.
  - **ATM** button: *chart test SL / TP* (default: the ATM picked in the panel, or a card you pressed **Use** on) or any saved ATM template (click to go through them; stop / target must be in ticks).
  - **Signals** button: which row (BUY, SELL, BUY+SELL, C-LONG, C-SHORT, C-L+C-S, ALL).
  - **SHOW TRADES** runs the chart-test simulation over all loaded candles with your filters, confirmation, trail, reverse and daily limits, and lists the newest 60 trades: entry time, side + pattern, exit reason (*Target*, *Stop*, *Trail*, *Reverse*, *Daily profit*, *Daily loss*), P&L and running total. Above the list: trades, win %, net, profit factor, max drawdown, longest losing streak and how the trades ended.
  - **Export CSV** writes every trade to `Documents\NinjaTrader 8\PAAF\PAAF_trades_<instrument>_<row>_<ATM>_<time>.csv` (entry / exit time and price, side, pattern, reason, ticks, P&L, running total, candles held).
- **Status** – last action, skipped signals and why.

## Rules worth knowing

- One position at a time: a signal that comes while a position (or an ATM still entering) is open is skipped and shown in Status.
- Orders are only sent in real time (live, Sim or Playback), never on historical bars.
- The strategy must run on a chart (the panel is where you arm the patterns).
- Position labels (entry / SL / TP with ticks and $) are drawn left of NinjaTrader's own order labels – adjust *Gap from right edge* if they overlap.

See `docs/design.md` for the full spec.
