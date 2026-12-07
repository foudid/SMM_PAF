# PAAF – design (v1.0, 2026-12-07)

## Why
Renato trades the SMM patterns (from his colleague's Wave Runner EMS v8.2) on MNQ ninZaRenko charts and wants his own strategy: same patterns and arming, plus a MACD filter, candle / Bollinger trailing, and a live view of how each pattern performs on the chart with the current filters and ATM.

## Approaches considered
1. **Modify Wave Runner v8.2** (decompiled, 8,600 lines) – rejected: decompiled code, clashes with the colleague's DLL (`TradePanelSettings_v3`, class names), hard to maintain.
2. **New strategy reading SMM - Main** – rejected after reading SMM: its HA plot values are only filled when "Plot Heiken Ashi" is on, which also hides the chart bars when hosted; the trend colour is private.
3. **New strategy that computes the SMM values itself (chosen)** – ~40 lines port of SMM - Main v1.05 maths (HA, ATR(8)×1.3 trend switch, EMA 21, candle colour), no dependency on SMM or the colleague's DLL; the chart template keeps SMM for visuals.

## Decided with Renato
- Patterns: Buy Long, Sell Short, Continue Long, Continue Short (colleague's definitions). Reversal Doji, Bollinger Cross, BE buttons, manual click entry, scale-in, P&L curve, trade markers, floating panel: dropped.
- Arming Off / Single / Repeat per pattern; confirmation candles 0-3.
- Entry on candle close through the selected ATM template.
- EMA filter on/off; MACD filter on/off with MACD Avg rescaled 0-100 over N bars (default 50), short ≥ 90, long ≤ 10; separate indicator "PAAF MACD 0-100" to see it.
- Trail: Off / 1-4 candles / Bollinger middle.
- Kept from Wave Runner: time window, max profit / loss, position labels, header (name **PAAF**, account, total PnL, unrealized, position).
- Chart test (option B): per-pattern simulation on the loaded bars with current filters + ATM stop/target.

## Calls made by Claude (check these)
- One position at a time; signals during an open position are skipped, not queued.
- MACD filter is checked on the signal candle (not again at the confirmation candle).
- Trail also manages manual positions on the same account + instrument (as Wave Runner did).
- Bollinger trail period default 15 to match the chart's Bollinger(2,15).
- Filtered-out signals drawn faded (option to hide).
- Chart test: stop counted first when stop and target are inside one candle; open trade at the end not counted; ATM auto-BE / auto-trail not simulated; stop/target read from the ATM selected in the panel (Ticks / Price / Currency modes), fallback properties otherwise.
- Max profit / loss uses account realized + unrealized for the session (as Wave Runner).
