//////////////////////////////////////////////////////////////////////////////////////////////////////
//  Strategy    : PAAF
//  Description : Arms and trades the four SMM patterns (Buy Long, Sell Short, Continue Long,
//                Continue Short) on Renko candle close through an ATM template, with EMA / MACD /
//                time filters, candle or Bollinger trailing, max profit / loss, position labels
//                and a right-side panel with a live "chart test" of every pattern.
//
//                The SMM trend colour, Heiken Ashi candles and real-close dot are calculated inside
//                the strategy with the same maths as SMM - Main v1.05, so the strategy does not need
//                the indicator on the chart (keep it there for the visuals). Set the "SMM match"
//                settings to the same values as your SMM - Main indicator.
//
//  Needs       : Indicators/PAAFMacd100.cs (shares the MACD 0-100 maths).
//  History     : 07-Dec-2026  1.0  Initial version.
//                07-Dec-2026  1.1  Chart test: BUY+SELL row (Buy Long + Sell Short together).
//                07-Dec-2026  1.2  Time window start / end adjustable from the panel.
//                07-Dec-2026  1.3  Optimizer: stop x target grid with train / test split, best 5, CSV export.
//                07-Dec-2026  1.4  Daily profit / loss adjustable in the panel and applied in the chart test + optimizer.
//                07-Dec-2026  1.5  Optimizer: ranking choice (default weakest PF of train / test), hide test losers, card for your own SL / TP.
//                07-Dec-2026  1.6  Optimizer: daily profit / loss search, "net per $ of drawdown" ranking.
//                07-Dec-2026  1.7  Chart test: daily limits also close the open trade at the limit price, as live does.
//                11-Dec-2026  1.8  REVERSE switch: an opposite signal closes the open trade and takes the new one
//                                  (live, chart test and optimizer). Off = the opposite signal is skipped, as before.
//                11-Dec-2026  1.9  Chart test / optimizer: C-L+C-S row (Continue Long + Continue Short together).
//                11-Dec-2026  2.0  TRADES section: every simulated trade of one ATM (or the chart test's SL / TP) and one
//                                  signal row, with exit reason, running total, losing streak; CSV export. Optimizer unchanged.
//                11-Dec-2026  2.1  Wider panel (300 px, was 245) and a "Panel width" setting in 10. Panel.
//////////////////////////////////////////////////////////////////////////////////////////////////////

#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Indicators;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
	public enum PAAFCandleColoring { Trend, ProfitWave, CandleBody }
	public enum PAAFTrailMode { Off, Candles1, Candles2, Candles3, Candles4, Bollinger }
	public enum PAAFArm { Off, Single, Repeat }

	/// <summary>Lists the saved ATM templates in the strategy's properties.</summary>
	public class PAAFAtmTemplateConverter : StringConverter
	{
		public override bool GetStandardValuesSupported(ITypeDescriptorContext context) { return true; }
		public override bool GetStandardValuesExclusive(ITypeDescriptorContext context) { return false; }

		public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext context)
		{
			return new StandardValuesCollection(ListTemplates());
		}

		public static List<string> ListTemplates()
		{
			List<string> list = new List<string>();
			try
			{
				string dir = Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "templates", "AtmStrategy");
				if (Directory.Exists(dir))
					foreach (string f in Directory.GetFiles(dir, "*.xml"))
						list.Add(Path.GetFileNameWithoutExtension(f));
				list.Sort(StringComparer.CurrentCultureIgnoreCase);
			}
			catch { }
			return list;
		}
	}

	public class PAAF : Strategy
	{
		public const string Version = "2.1";

		#region Signal constants

		private const int SIG_BUY		= 0;
		private const int SIG_SELL		= 1;
		private const int SIG_CLONG		= 2;
		private const int SIG_CSHORT	= 3;
		private static readonly string[] SigLabel	= { "BUY", "SELL", "C-LONG", "C-SHORT" };
		private static readonly string[] SigName	= { "Buy Long", "Sell Short", "Cont. Long", "Cont. Short" };

		private static bool IsLongSig(int t) { return t == SIG_BUY || t == SIG_CLONG; }

		// Chart test rows: pattern bit masks (1 = BUY, 2 = SELL, 4 = C-LONG, 8 = C-SHORT).
		// BUY+SELL, C-L+C-S and ALL trade their patterns together, one trade at a time.
		private static readonly int[] TestMasks		= { 1, 2, 3, 4, 8, 12, 15 };
		private static readonly string[] TestNames	= { "BUY", "SELL", "BUY+SELL", "C-LONG", "C-SHORT", "C-L+C-S", "ALL" };
		private static readonly int[] TestSig		= { SIG_BUY, SIG_SELL, -1, SIG_CLONG, SIG_CSHORT, -1, -1 };
		private const int ROW_ALL					= 6;

		#endregion

		#region Data classes

		private class BarRec
		{
			public int Bar;
			public DateTime Time;
			public double O, H, L, C;			// real candle
			public double SO, SH, SL, SC;		// source candle (Heiken Ashi when enabled)
			public double Atr, TrendUp, TrendDown, Ema21;
			public int TrendSwitch;
			public int Color;					// SMM candle colour: 1 bullish, -1 bearish
			public double Ema, Macd, BbMid;		// filter values on this bar
			public bool[] Pat = new bool[4];
			public int Entered = -1;			// pattern the strategy entered on this bar (live)
			public bool SessionStart;			// first candle of a trading session (daily limits reset here)
		}

		/// <summary>One simulated trade, for the TRADES section.</summary>
		private class SimTrade
		{
			public DateTime EntryTime, ExitTime;
			public int Type, Bars;
			public bool Long;
			public double Entry, Exit, Pnl;
			public string Reason;
		}

		private class Pending
		{
			public int Type;
			public int Remaining;
			public int LastBar;
		}

		private class TestRow
		{
			public int Trades, Wins;
			public double Net, GrossWin, GrossLoss;
			public double MaxDD;				// worst peak-to-trough of closed-trade equity ($, positive)
			public int Days, ProfitDays, LossDays;	// sessions simulated, sessions stopped by the daily profit target / loss limit

			public double PF { get { return GrossLoss > 0 ? GrossWin / GrossLoss : (GrossWin > 0 ? 999 : 0); } }
		}

		#endregion

		#region Runtime state

		private readonly object recsLock = new object();
		private readonly List<BarRec> recs = new List<BarRec>();
		private readonly List<Pending> pending = new List<Pending>();
		private BarRec lastRec;

		private EMA emaFilter;
		private MACD macd;
		private SMA bbSma;

		// Panel-controlled state (read by the data thread, written by the UI thread).
		private readonly PAAFArm[] arm = new PAAFArm[4];
		private volatile bool emaOn, macdOn, timeOn;
		private volatile int trailMode;			// 0 off, 1-4 candles, 5 Bollinger
		private volatile int confCount;			// 0-3 confirmation candles
		private volatile bool reverseOn;		// opposite signal closes the open trade and takes the new one

		// Reversal in progress (data thread only): close sent, waiting to be flat before the new entry.
		private int revType = -1;
		private BarRec revRec;
		private string revTemplate;
		private int revStartTick;
		private bool revFlattened;
		private volatile string liveTemplate = "";

		// ATM tracking.
		private string atmId, atmOrderId;
		private volatile bool atmCreated;
		private int atmCreatedBar = -1;

		// Limits.
		private volatile bool halted;
		private volatile string haltReason = "";
		private int lastLimitCheck;

		// Status line.
		private volatile string statusText = "";

		// Chart test.
		private TestRow[] testRows;
		private volatile int testVersion;
		private double simStopTicks, simTargetTicks, simQty;
		private volatile string simSource = "";
		private int testCandles;

		// Rendering.
		private double lastPrice;
		private int lastRefresh;
		private SharpDX.DirectWrite.TextFormat dxFont;
		private readonly Dictionary<Color, SharpDX.Direct2D1.SolidColorBrush> dxBrushes = new Dictionary<Color, SharpDX.Direct2D1.SolidColorBrush>();

		#endregion

		#region OnStateChange

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description						= "PAAF - arms and trades the SMM Buy / Sell / Continuation patterns with ATM, EMA + MACD filters, candle trailing and a chart test.";
				Name							= "PAAF";
				Calculate						= Calculate.OnBarClose;
				EntriesPerDirection				= 1;
				EntryHandling					= EntryHandling.AllEntries;
				IsExitOnSessionCloseStrategy	= false;
				ExitOnSessionCloseSeconds		= 30;
				IsFillLimitOnTouch				= false;
				MaximumBarsLookBack				= MaximumBarsLookBack.Infinite;
				OrderFillResolution				= OrderFillResolution.Standard;
				Slippage						= 0;
				StartBehavior					= StartBehavior.ImmediatelySubmit;
				TimeInForce						= TimeInForce.Gtc;
				TraceOrders						= false;
				RealtimeErrorHandling			= RealtimeErrorHandling.StopCancelClose;
				StopTargetHandling				= StopTargetHandling.PerEntryExecution;
				BarsRequiredToTrade				= 20;
				IsInstantiatedOnEachOptimizationIteration = true;

				// 01 Execution
				AtmTemplate						= "";

				// 02 Signals
				DojiPercent						= 20;
				DefaultConfirmationCandles		= 0;
				ReverseOnAtStart				= false;
				ShowSignalLabels				= true;
				ShowFilteredSignals				= true;
				BuyColor						= Brushes.Lime;
				SellColor						= Brushes.Red;
				ContLongColor					= Brushes.DarkGreen;
				ContShortColor					= Brushes.DarkRed;

				// 03 SMM match
				UseHeikenAshi					= true;
				CandleColoring					= PAAFCandleColoring.Trend;

				// 04 Filters
				EmaFilterOnAtStart				= true;
				EmaPeriod						= 100;
				MacdFilterOnAtStart				= false;
				MacdFast						= 10;
				MacdSlow						= 14;
				MacdSmooth						= 6;
				MacdLookback					= 50;
				MacdHighLevel					= 90;
				MacdLowLevel					= 10;

				// 05 Trail
				TrailAtStart					= PAAFTrailMode.Off;
				CandleTrailBufferTicks			= 0;
				BollingerPeriod					= 15;
				BollingerTrailBufferTicks		= 0;

				// 06 Time window
				TimeFilterOnAtStart				= false;
				StartTime						= "00:00";
				EndTime							= "17:00";

				// 07 Max profit / loss
				MaxProfit						= 0;
				MaxLoss							= 0;

				// 08 Chart test
				TestBars						= 0;
				TestStopTicks					= 60;
				TestTargetTicks					= 400;
				TestQuantity					= 1;

				// 09 Position labels
				ShowPositionLabels				= true;
				PositionLabelGap				= 120;

				// 10 Panel
				PanelScale						= 1.0;
				PanelWidth						= 300;

				// 11 Optimizer
				OptStopMin						= 20;
				OptStopMax						= 200;
				OptStopStep						= 10;
				OptTargetMin					= 20;
				OptTargetMax					= 600;
				OptTargetStep					= 20;
				OptMinTrades					= 30;
				OptTrainPercent					= 70;
				OptDayProfitMax					= 1500;
				OptDayProfitStep				= 50;
				OptDayLossMax					= 1500;
				OptDayLossStep					= 100;
			}
			else if (State == State.DataLoaded)
			{
				emaFilter	= EMA(Close, EmaPeriod);
				macd		= MACD(Close, MacdFast, MacdSlow, MacdSmooth);
				bbSma		= SMA(Close, BollingerPeriod);

				for (int i = 0; i < 4; i++) arm[i] = PAAFArm.Off;
				emaOn		= EmaFilterOnAtStart;
				macdOn		= MacdFilterOnAtStart;
				timeOn		= TimeFilterOnAtStart;
				trailMode	= (int)TrailAtStart;
				confCount	= Math.Max(0, Math.Min(3, DefaultConfirmationCandles));
				reverseOn	= ReverseOnAtStart;
				liveTemplate = AtmTemplate ?? "";
				LoadSimParamsFromTemplateFile(liveTemplate);
			}
			else if (State == State.Historical)
			{
				if (ChartControl != null)
					ChartControl.Dispatcher.InvokeAsync(new Action(AddPanel));
			}
			else if (State == State.Realtime)
			{
				RunTest();
			}
			else if (State == State.Terminated)
			{
				DisposeDx();
				if (ChartControl != null)
					ChartControl.Dispatcher.InvokeAsync(new Action(RemovePanel));
			}
		}

		#endregion

		#region OnBarUpdate

		protected override void OnBarUpdate()
		{
			if (BarsInProgress != 0)
				return;

			BarRec rec = ComputeBar();
			lock (recsLock)
			{
				while (recs.Count < CurrentBar) recs.Add(null);
				if (recs.Count == CurrentBar) recs.Add(rec);
				else recs[CurrentBar] = rec;
			}
			lastRec = rec;

			if (State != State.Realtime)
				return;

			if (Bars.IsFirstBarOfSession && halted)
			{
				halted = false;
				haltReason = "";
				SetStatus("New session - trading resumed");
			}

			CheckLimits();

			if (CurrentBar >= BarsRequiredToTrade)
			{
				ApplyTrail(rec);
				ContinueReverse();
				if (!halted)
				{
					ProcessPending(rec);
					CheckSignals(rec);
				}
			}

			RunTest();
		}

		/// <summary>Same maths as SMM - Main v1.05: Heiken Ashi, 1.3 x ATR(8) trend switch, EMA(21), candle colour.</summary>
		private BarRec ComputeBar()
		{
			BarRec p = null;
			lock (recsLock)
			{
				if (CurrentBar > 0 && CurrentBar - 1 < recs.Count)
					p = recs[CurrentBar - 1];
			}

			BarRec r = new BarRec();
			r.Bar	= CurrentBar;
			r.SessionStart = CurrentBar == 0 || Bars.IsFirstBarOfSession;
			r.Time	= Time[0];
			r.O = Open[0]; r.H = High[0]; r.L = Low[0]; r.C = Close[0];

			// Heiken Ashi (or the real candle).
			if (!UseHeikenAshi || p == null)
			{
				r.SO = r.O; r.SH = r.H; r.SL = r.L; r.SC = r.C;
			}
			else
			{
				r.SC = (r.O + r.H + r.L + r.C) * 0.25;
				r.SO = (p.SO + p.SC) * 0.5;
				r.SH = Math.Max(r.H, r.SO);
				r.SL = Math.Min(r.L, r.SO);
			}

			// ATR(8) - same running average as SimpleMoneyMetricsCommon.AverageTrueRange.
			if (p == null)
				r.Atr = r.SH - r.SL;
			else
			{
				double tr = Math.Max(Math.Abs(r.SL - p.SC), Math.Max(r.SH - r.SL, Math.Abs(r.SH - p.SC)));
				int m = Math.Min(CurrentBar + 1, 8);
				r.Atr = ((m - 1) * p.Atr + tr) / m;
			}

			double up = (r.SH + r.SL) / 2.0 - 1.3 * r.Atr;
			double dn = (r.SH + r.SL) / 2.0 + 1.3 * r.Atr;

			if (p == null)
			{
				r.TrendUp		= up;
				r.TrendDown		= dn;
				r.TrendSwitch	= 1;
				r.Ema21			= r.SC;
			}
			else
			{
				r.TrendUp		= p.SC > p.TrendUp ? Math.Max(up, p.TrendUp) : up;
				r.TrendDown		= p.SC < p.TrendDown ? Math.Min(dn, p.TrendDown) : dn;
				r.TrendSwitch	= r.SC > p.TrendDown ? 1 : (r.SC < p.TrendUp ? -1 : p.TrendSwitch);
				double k		= 2.0 / (1 + 21);
				r.Ema21			= r.SC * k + (1 - k) * p.Ema21;
			}

			// Candle colour.
			int prevColor = p != null ? p.Color : 0;
			r.Color = r.SC > r.SO ? 1 : (r.SC < r.SO ? -1 : prevColor);
			if (CandleColoring == PAAFCandleColoring.Trend)
				r.Color = r.TrendSwitch == 1 ? 1 : -1;
			else if (CandleColoring == PAAFCandleColoring.ProfitWave)
				r.Color = r.SC > r.Ema21 ? 1 : (r.SC < r.Ema21 ? -1 : prevColor);

			// Filter values.
			r.Ema	= emaFilter[0];
			r.Macd	= CurrentBar >= 1 ? PAAFMacd100.Normalize(macd.Avg, MacdLookback, CurrentBar) : 50.0;
			r.BbMid	= bbSma[0];

			// Patterns. The dot is the real close.
			double bodyTop	= Math.Max(r.SO, r.SC);
			double bodyBot	= Math.Min(r.SO, r.SC);
			double range	= r.SH - r.SL;
			bool doji		= range > 0 && Math.Abs(r.SC - r.SO) <= range * (DojiPercent / 100.0);

			r.Pat[SIG_BUY]		= p != null && p.Color == -1 && r.Color == 1 && r.C > bodyTop;
			r.Pat[SIG_SELL]		= p != null && p.Color == 1 && r.Color == -1 && r.C < bodyBot;
			r.Pat[SIG_CLONG]	= r.Color == 1 && r.C > bodyTop && doji;
			r.Pat[SIG_CSHORT]	= r.Color == -1 && r.C < bodyBot && doji;

			return r;
		}

		#endregion

		#region Filters and patterns

		private bool PassesFilters(BarRec r, int t, bool useEma, bool useMacd, bool useTime)
		{
			bool isLong = IsLongSig(t);
			if (useEma && !(isLong ? r.C > r.Ema : r.C < r.Ema))
				return false;
			if (useMacd && !(isLong ? r.Macd <= MacdLowLevel : r.Macd >= MacdHighLevel))
				return false;
			if (useTime && !InTimeWindow(r.Time))
				return false;
			return true;
		}

		private bool PassesFilters(BarRec r, int t)
		{
			return PassesFilters(r, t, emaOn, macdOn, timeOn);
		}

		private static bool IsConfirmation(BarRec r, bool isLong)
		{
			if (isLong)
				return r.Color == 1 && r.C > Math.Max(r.SO, r.SC);
			return r.Color == -1 && r.C < Math.Min(r.SO, r.SC);
		}

		private class TimeWindow
		{
			public string StartText, EndText;
			public TimeSpan Start, End;
			public bool Valid;
		}
		private TimeWindow timeWindowCache;

		private bool InTimeWindow(DateTime t)
		{
			// Parsed once per change of Start / End (the optimizer calls this millions of times).
			TimeWindow w = timeWindowCache;
			if (w == null || w.StartText != StartTime || w.EndText != EndTime)
			{
				w = new TimeWindow { StartText = StartTime, EndText = EndTime };
				w.Valid = TimeSpan.TryParse(StartTime, CultureInfo.InvariantCulture, out w.Start) && TimeSpan.TryParse(EndTime, CultureInfo.InvariantCulture, out w.End);
				timeWindowCache = w;
			}
			if (!w.Valid)
				return true;
			TimeSpan s = w.Start, e = w.End;
			TimeSpan now = t.TimeOfDay;
			if (s <= e)
				return now >= s && now <= e;
			return now >= s || now <= e;			// window over midnight
		}

		#endregion

		#region Live signals and entries

		private void ProcessPending(BarRec rec)
		{
			foreach (Pending p in pending.ToList())
			{
				if (p.LastBar >= rec.Bar)
					continue;
				p.LastBar = rec.Bar;

				if (arm[p.Type] == PAAFArm.Off)
				{
					pending.Remove(p);
					continue;
				}
				if (!IsConfirmation(rec, IsLongSig(p.Type)))
				{
					pending.Remove(p);
					SetStatus(SigName[p.Type] + " cancelled - confirmation candle failed");
					continue;
				}
				p.Remaining--;
				if (p.Remaining <= 0)
				{
					pending.Remove(p);
					TryEnter(p.Type, rec);
				}
			}
		}

		private void CheckSignals(BarRec rec)
		{
			for (int t = 0; t < 4; t++)
			{
				if (arm[t] == PAAFArm.Off || !rec.Pat[t] || !PassesFilters(rec, t))
					continue;

				if (confCount > 0)
				{
					if (!pending.Any(x => x.Type == t))
					{
						pending.Add(new Pending { Type = t, Remaining = confCount, LastBar = rec.Bar });
						SetStatus(SigName[t] + " - waiting for " + confCount + " confirmation candle(s)");
					}
				}
				else
					TryEnter(t, rec);
			}
		}

		private void TryEnter(int t, BarRec rec)
		{
			if (halted)
				return;

			string tpl = liveTemplate;
			if (string.IsNullOrWhiteSpace(tpl))
			{
				SetStatus(SigName[t] + " skipped - pick an ATM template");
				return;
			}

			if (revType >= 0)
			{
				SetStatus(SigName[t] + " skipped - reversal in progress");
				return;
			}

			string reason;
			if (!CanOpen(out reason))
			{
				Position pos = GetAccountPosition();
				if (reverseOn && pos != null && (pos.MarketPosition == MarketPosition.Long) != IsLongSig(t))
				{
					StartReverse(t, rec, tpl);
					return;
				}
				SetStatus(SigName[t] + " skipped - " + reason);
				return;
			}

			SendAtm(IsLongSig(t), tpl);
			rec.Entered = t;
			if (arm[t] == PAAFArm.Single)
				arm[t] = PAAFArm.Off;
			SetStatus(SigName[t] + " entered (" + tpl + ")");
		}

		/// <summary>REVERSE on: an opposite signal closes the open trade; the new entry follows once the account is flat.</summary>
		private void StartReverse(int t, BarRec rec, string tpl)
		{
			revType			= t;
			revRec			= rec;
			revTemplate		= tpl;
			revStartTick	= Environment.TickCount;
			revFlattened	= false;
			pending.Clear();

			bool closed = false;
			string id = atmId;
			if (id != null && atmCreated)
			{
				try
				{
					AtmStrategyClose(id);
					closed = true;
				}
				catch (Exception ex)
				{
					Print(Name + " ATM close error: " + ex.Message);
				}
			}
			if (!closed)
			{
				revFlattened = true;
				FlattenInstrument();
			}
			SetStatus(SigName[t] + " - reversing: closing the " + (IsLongSig(t) ? "short" : "long"));
			ContinueReverse();
		}

		/// <summary>Called on every candle and every 250 ms: enters the reversal trade once flat.</summary>
		private void ContinueReverse()
		{
			if (revType < 0)
				return;
			if (halted)
			{
				CancelReverse("Reversal cancelled - " + haltReason + " hit");
				return;
			}

			string reason;
			if (CanOpen(out reason))
			{
				int t = revType;
				BarRec rec = revRec;
				string tpl = revTemplate;
				CancelReverse(null);
				SendAtm(IsLongSig(t), tpl);
				if (rec != null)
					rec.Entered = t;
				if (arm[t] == PAAFArm.Single)
					arm[t] = PAAFArm.Off;
				SetStatus(SigName[t] + " entered - reversed (" + tpl + ")");
				return;
			}

			int age = Environment.TickCount - revStartTick;
			if (age > 3000 && !revFlattened)
			{
				revFlattened = true;			// the ATM close did not leave the account flat: flatten the instrument
				FlattenInstrument();
			}
			else if (age > 15000)
				CancelReverse("Reversal cancelled - still not flat after 15 s (" + reason + ")");
		}

		private void CancelReverse(string status)
		{
			revType = -1;
			revRec = null;
			revTemplate = null;
			if (status != null)
				SetStatus(status);
		}

		private bool CanOpen(out string reason)
		{
			reason = "";
			if (Account == null)
			{
				reason = "no account";
				return false;
			}

			Position pos = GetAccountPosition();
			if (pos != null)
			{
				reason = "position open (" + pos.MarketPosition + " " + pos.Quantity + ")";
				return false;
			}

			if (atmId != null)
			{
				if (!atmCreated)
				{
					if (CurrentBar - atmCreatedBar <= 3)
					{
						reason = "ATM still starting";
						return false;
					}
					atmId = null;
				}
				else
				{
					string[] st = GetAtmStrategyEntryOrderStatus(atmOrderId);
					if (st != null && st.Length > 2 && st[2] != "Filled" && st[2] != "Cancelled" && st[2] != "Rejected")
					{
						reason = "entry order still " + st[2];
						return false;
					}
					if (GetAtmStrategyMarketPosition(atmId) != MarketPosition.Flat)
					{
						reason = "ATM still open";
						return false;
					}
					atmId = null;
				}
			}
			return true;
		}

		private void SendAtm(bool isLong, string template)
		{
			string newAtmId		= GetAtmStrategyUniqueId();
			string newOrderId	= GetAtmStrategyUniqueId();
			atmId			= newAtmId;
			atmOrderId		= newOrderId;
			atmCreated		= false;
			atmCreatedBar	= CurrentBar;

			AtmStrategyCreate(isLong ? OrderAction.Buy : OrderAction.SellShort, OrderType.Market, 0, 0, TimeInForce.Day,
				newOrderId, template, newAtmId, (errorCode, callbackId) =>
				{
					if (callbackId != newAtmId)
						return;
					if (errorCode == ErrorCode.NoError)
						atmCreated = true;
					else
					{
						if (atmId == newAtmId)
							atmId = null;
						SetStatus("ATM create failed: " + errorCode);
					}
				});
		}

		private Position GetAccountPosition()
		{
			if (Account == null)
				return null;
			lock (Account.Positions)
				return Account.Positions.FirstOrDefault(p => p.Instrument == Instrument && p.MarketPosition != MarketPosition.Flat);
		}

		private List<Order> WorkingExitOrders(bool positionIsLong, bool stops)
		{
			List<Order> list = new List<Order>();
			if (Account == null)
				return list;
			lock (Account.Orders)
			{
				foreach (Order o in Account.Orders)
				{
					if (o.Instrument != Instrument)
						continue;
					if (o.OrderState != OrderState.Working && o.OrderState != OrderState.Accepted && o.OrderState != OrderState.TriggerPending)
						continue;
					bool exitSide = positionIsLong
						? (o.OrderAction == OrderAction.Sell)
						: (o.OrderAction == OrderAction.BuyToCover || o.OrderAction == OrderAction.Buy);
					if (!exitSide)
						continue;
					bool isStop = o.OrderType == OrderType.StopMarket || o.OrderType == OrderType.StopLimit;
					bool isTarget = o.OrderType == OrderType.Limit || o.OrderType == OrderType.MIT;
					if ((stops && isStop) || (!stops && isTarget))
						list.Add(o);
				}
			}
			return list;
		}

		#endregion

		#region Trail

		/// <summary>New stop for a trail mode on bar index i of the list, or NaN.</summary>
		private double TrailStopAt(List<BarRec> list, int i, bool isLong, int mode)
		{
			double tick = TickSize;
			if (mode == 5)
			{
				double mid = list[i].BbMid;
				if (double.IsNaN(mid) || mid <= 0 || i < BollingerPeriod)
					return double.NaN;
				return Instrument.MasterInstrument.RoundToTickSize(mid + (isLong ? -BollingerTrailBufferTicks : BollingerTrailBufferTicks) * tick);
			}
			if (mode < 1 || mode > 4 || i - mode + 1 < 0)
				return double.NaN;

			double ext = isLong ? double.MaxValue : double.MinValue;
			for (int j = i - mode + 1; j <= i; j++)
			{
				BarRec b = list[j];
				if (b == null)
					return double.NaN;
				ext = isLong ? Math.Min(ext, b.L) : Math.Max(ext, b.H);
			}
			return Instrument.MasterInstrument.RoundToTickSize(ext + (isLong ? -CandleTrailBufferTicks : CandleTrailBufferTicks) * tick);
		}

		private void ApplyTrail(BarRec rec)
		{
			int mode = trailMode;
			if (mode == 0)
				return;

			Position pos = GetAccountPosition();
			if (pos == null)
				return;
			bool isLong = pos.MarketPosition == MarketPosition.Long;

			double stop;
			lock (recsLock)
				stop = TrailStopAt(recs, rec.Bar, isLong, mode);
			if (double.IsNaN(stop))
				return;

			double half = TickSize / 2.0;
			List<Order> stops = WorkingExitOrders(isLong, true)
				.Where(o => isLong ? o.StopPrice < stop - half : o.StopPrice > stop + half)
				.ToList();
			if (stops.Count == 0)
				return;

			double market = isLong ? GetCurrentBid() : GetCurrentAsk();
			if (market <= 0)
				market = rec.C;
			if (isLong ? stop >= market : stop <= market)
			{
				SetStatus("Trail held: " + FormatPrice(stop) + " is through the market");
				return;
			}

			foreach (Order o in stops)
			{
				if (o.OrderType == OrderType.StopLimit)
					o.LimitPriceChanged = Instrument.MasterInstrument.RoundToTickSize(o.LimitPrice + (stop - o.StopPrice));
				o.StopPriceChanged = stop;
			}
			try
			{
				Account.Change(stops);
				SetStatus("Stop trailed to " + FormatPrice(stop) + " (" + TrailLabel(mode) + ")");
			}
			catch (Exception ex)
			{
				SetStatus("Trail failed: " + ex.Message);
			}
		}

		private static string TrailLabel(int mode)
		{
			switch (mode)
			{
				case 0: return "Off";
				case 5: return "Bollinger";
				case 1: return "1 candle";
				default: return mode + " candles";
			}
		}

		#endregion

		#region Max profit / loss

		protected override void OnMarketData(MarketDataEventArgs e)
		{
			if (State != State.Realtime || e.MarketDataType != MarketDataType.Last)
				return;

			lastPrice = e.Price;
			int now = Environment.TickCount;
			if (now - lastLimitCheck >= 250)
			{
				lastLimitCheck = now;
				CheckLimits();
				ContinueReverse();
			}
			if (ShowPositionLabels && now - lastRefresh >= 250 && GetAccountPosition() != null)
			{
				lastRefresh = now;
				ForceRefresh();
			}
		}

		private double SessionPnl()
		{
			if (Account == null)
				return 0;
			Currency cur = Account.Denomination;
			return Account.Get(AccountItem.RealizedProfitLoss, cur) + Account.Get(AccountItem.UnrealizedProfitLoss, cur);
		}

		private void CheckLimits()
		{
			if (halted || Account == null || (MaxProfit <= 0 && MaxLoss <= 0))
				return;
			double pnl = SessionPnl();
			if (MaxProfit > 0 && pnl >= MaxProfit)
				Halt("Max Profit");
			else if (MaxLoss > 0 && pnl <= -MaxLoss)
				Halt("Max Loss");
		}

		private void Halt(string reason)
		{
			halted		= true;
			haltReason	= reason;
			pending.Clear();
			CancelReverse(null);
			for (int i = 0; i < 4; i++) arm[i] = PAAFArm.Off;
			FlattenInstrument();
			SetStatus(reason + " hit - flattened, trading halted until next session");
		}

		private void FlattenInstrument()
		{
			try
			{
				if (Account != null)
					Account.Flatten(new[] { Instrument });
			}
			catch (Exception ex)
			{
				Print(Name + " flatten error: " + ex.Message);
			}
		}

		#endregion

		#region Chart test (simulation)

		/// <summary>Replays every signal on the loaded bars with the current filters, confirmation, trail and the ATM stop / target.</summary>
		private void RunTest()
		{
			List<BarRec> snap;
			lock (recsLock)
				snap = new List<BarRec>(recs);

			int n = snap.Count;
			int start = TestBars > 0 ? Math.Max(1, n - TestBars) : 1;

			bool useEma = emaOn, useMacd = macdOn, useTime = timeOn, rev = reverseOn;
			int conf = confCount, trail = trailMode;
			double stopT = simStopTicks > 0 ? simStopTicks : TestStopTicks;
			double tgtT = simTargetTicks > 0 ? simTargetTicks : TestTargetTicks;
			double qty = simQty > 0 ? simQty : TestQuantity;

			TestRow[] rows = new TestRow[TestMasks.Length];
			for (int k = 0; k < TestMasks.Length; k++)
				rows[k] = Simulate(snap, start, TestMasks[k], useEma, useMacd, useTime, conf, trail, rev, stopT, tgtT, qty, MaxProfit, MaxLoss);

			testRows	= rows;
			testCandles	= Math.Max(0, n - start);
			testVersion++;
		}

		private TestRow Simulate(List<BarRec> list, int start, int mask, bool useEma, bool useMacd, bool useTime,
			int conf, int trail, bool rev, double stopTicks, double targetTicks, double qty, double dayProfit, double dayLoss)
		{
			return Simulate(list, start, list.Count, mask, useEma, useMacd, useTime, conf, trail, rev, stopTicks, targetTicks, qty, dayProfit, dayLoss);
		}

		/// <summary>Simulates bars [start, end). A trade still open at 'end' is not counted.
		/// dayProfit / dayLoss (0 = off): once the session's closed trades reach +dayProfit or -dayLoss, no new trade until the next session.
		/// rev: an opposite signal closes the open trade at that candle's close and opens the new one there.</summary>
		private TestRow Simulate(List<BarRec> list, int start, int end, int mask, bool useEma, bool useMacd, bool useTime,
			int conf, int trail, bool rev, double stopTicks, double targetTicks, double qty, double dayProfit, double dayLoss,
			List<SimTrade> log = null)
		{
			double equity = 0, peak = 0;
			double dayPnl = 0;
			bool dayStopped = false;
			TestRow row		= new TestRow();
			double tick		= TickSize;
			double pv		= Instrument.MasterInstrument.PointValue;
			bool inPos		= false, isLong = false;
			double entry	= 0, stop = 0, target = 0;
			int entryBar	= -1, entryType = -1;
			double initStop	= 0;
			List<Pending> pend = new List<Pending>();

			for (int i = Math.Max(0, start); i < Math.Min(end, list.Count); i++)
			{
				BarRec r = list[i];
				if (r == null)
					continue;

				// 0. New session: daily P&L and the daily stop start again.
				if (r.SessionStart || i == Math.Max(0, start))
				{
					dayPnl = 0;
					dayStopped = false;
					row.Days++;
				}

				// 1. Exits during the candle. If stop and target are both inside one candle the stop counts.
				//    Like live, the daily limits also act on the open trade: the day is flattened at the price
				//    where the session's P&L (closed trades + this trade) reaches +dayProfit or -dayLoss.
				if (inPos)
				{
					double effStop = stop;
					double effTarget = targetTicks > 0 ? target : double.NaN;
					double perPoint = pv * qty;
					if (perPoint > 0)
					{
						if (dayProfit > 0)
						{
							double need = Math.Max(0, dayProfit - dayPnl);
							double dayTp = entry + (isLong ? 1 : -1) * Math.Ceiling(need / perPoint / tick - 1e-9) * tick;
							if (double.IsNaN(effTarget) || (isLong ? dayTp < effTarget : dayTp > effTarget))
								effTarget = dayTp;
						}
						if (dayLoss > 0)
						{
							double room = Math.Max(0, dayLoss + dayPnl);
							double daySl = entry - (isLong ? 1 : -1) * Math.Ceiling(room / perPoint / tick - 1e-9) * tick;
							if (isLong ? daySl > effStop : daySl < effStop)
								effStop = daySl;
						}
					}

					double exit = double.NaN;
					if (isLong)
					{
						if (r.L <= effStop) exit = effStop;
						else if (!double.IsNaN(effTarget) && r.H >= effTarget) exit = effTarget;
					}
					else
					{
						if (r.H >= effStop) exit = effStop;
						else if (!double.IsNaN(effTarget) && r.L <= effTarget) exit = effTarget;
					}

					if (!double.IsNaN(exit))
					{
						double pnl = (exit - entry) * (isLong ? 1 : -1) * pv * qty;
						BookTrade(row, pnl, ref equity, ref peak, ref dayPnl, ref dayStopped, dayProfit, dayLoss);
						inPos = false;
						if (log != null)
						{
							string why = exit == effStop
								? (effStop != stop ? "Daily loss" : (stop != initStop ? "Trail" : "Stop"))
								: (targetTicks > 0 && effTarget == target ? "Target" : "Daily profit");
							LogTrade(log, list, entryBar, i, entryType, isLong, entry, exit, pnl, why);
						}
					}
					else if (trail != 0)
					{
						// 2. Trail at the candle close.
						double ns = TrailStopAt(list, i, isLong, trail);
						if (!double.IsNaN(ns))
						{
							if (isLong && ns > stop && ns < r.C) stop = ns;
							if (!isLong && ns < stop && ns > r.C) stop = ns;
						}
					}
				}

				if (dayStopped)
				{
					pend.Clear();
					continue;		// daily target or loss limit reached: no new trade until the next session
				}

				// 3. Signals waiting for confirmation candles.
				foreach (Pending p in pend.ToList())
				{
					if (!IsConfirmation(r, IsLongSig(p.Type)))
					{
						pend.Remove(p);
						continue;
					}
					p.Remaining--;
					if (p.Remaining <= 0)
					{
						pend.Remove(p);
						bool sigLong = IsLongSig(p.Type);
						if (inPos && rev && sigLong != isLong && entryBar != i)
						{
							double rpnl = (r.C - entry) * (isLong ? 1 : -1) * pv * qty;
							BookTrade(row, rpnl, ref equity, ref peak, ref dayPnl, ref dayStopped, dayProfit, dayLoss);
							inPos = false;
							LogTrade(log, list, entryBar, i, entryType, isLong, entry, r.C, rpnl, "Reverse");
						}
						if (!inPos && !dayStopped)
						{
							inPos	= true;
							isLong	= sigLong;
							entry	= r.C;
							entryBar = i;
							entryType = p.Type;
							stop	= entry + (isLong ? -stopTicks : stopTicks) * tick;
							initStop = stop;
							target	= entry + (isLong ? targetTicks : -targetTicks) * tick;
						}
					}
				}

				// 4. New signals at the candle close.
				for (int t = 0; t < 4; t++)
				{
					if ((mask & (1 << t)) == 0 || !r.Pat[t] || !PassesFilters(r, t, useEma, useMacd, useTime))
						continue;
					if (conf > 0)
					{
						if (!pend.Any(x => x.Type == t))
							pend.Add(new Pending { Type = t, Remaining = conf, LastBar = i });
					}
					else
					{
						bool sigLong = IsLongSig(t);
						if (inPos && rev && sigLong != isLong && entryBar != i)
						{
							double rpnl = (r.C - entry) * (isLong ? 1 : -1) * pv * qty;
							BookTrade(row, rpnl, ref equity, ref peak, ref dayPnl, ref dayStopped, dayProfit, dayLoss);
							inPos = false;
							LogTrade(log, list, entryBar, i, entryType, isLong, entry, r.C, rpnl, "Reverse");
						}
						if (!inPos && !dayStopped)
						{
							inPos	= true;
							isLong	= sigLong;
							entry	= r.C;
							entryBar = i;
							entryType = t;
							stop	= entry + (isLong ? -stopTicks : stopTicks) * tick;
							initStop = stop;
							target	= entry + (isLong ? targetTicks : -targetTicks) * tick;
						}
					}
				}
			}
			return row;		// a trade still open on the last candle is not counted
		}

		private static void LogTrade(List<SimTrade> log, List<BarRec> list, int entryBar, int exitBar, int type, bool isLong,
			double entry, double exit, double pnl, string reason)
		{
			if (log == null || entryBar < 0 || entryBar >= list.Count || exitBar >= list.Count || list[entryBar] == null || list[exitBar] == null)
				return;
			log.Add(new SimTrade { EntryTime = list[entryBar].Time, ExitTime = list[exitBar].Time, Type = type, Long = isLong,
				Entry = entry, Exit = exit, Pnl = pnl, Reason = reason, Bars = exitBar - entryBar });
		}

		/// <summary>Books one closed simulated trade: totals, drawdown, and the session's daily limits.</summary>
		private static void BookTrade(TestRow row, double pnl, ref double equity, ref double peak, ref double dayPnl, ref bool dayStopped,
			double dayProfit, double dayLoss)
		{
			row.Trades++;
			row.Net += pnl;
			if (pnl > 0) { row.Wins++; row.GrossWin += pnl; }
			else row.GrossLoss -= pnl;
			equity += pnl;
			peak = Math.Max(peak, equity);
			row.MaxDD = Math.Max(row.MaxDD, peak - equity);

			dayPnl += pnl;
			if (!dayStopped && dayProfit > 0 && dayPnl >= dayProfit - 1e-6) { dayStopped = true; row.ProfitDays++; }
			else if (!dayStopped && dayLoss > 0 && dayPnl <= -dayLoss + 1e-6) { dayStopped = true; row.LossDays++; }
		}

		/// <summary>Reads stop / target / quantity from the ATM picked in the panel.</summary>
		private void LoadSimParamsFromAtm(AtmStrategy atm)
		{
			try
			{
				if (atm == null || atm.Brackets == null || atm.Brackets.Length == 0)
				{
					LoadSimParamsFromTemplateFile(liveTemplate);
					return;
				}
				NinjaTrader.Cbi.Bracket b = atm.Brackets[0];
				double s = ToTicks(b.StopLoss, atm.CalculationMode);
				double t = ToTicks(b.Target, atm.CalculationMode);
				int q = atm.EntryQuantity > 0 ? atm.EntryQuantity : atm.Brackets.Sum(x => x.Quantity);
				if (double.IsNaN(s) || s <= 0)
				{
					simStopTicks = simTargetTicks = simQty = 0;
					simSource = "fallback (ATM mode " + atm.CalculationMode + ")";
					return;
				}
				simStopTicks	= s;
				simTargetTicks	= double.IsNaN(t) ? 0 : t;
				simQty			= q > 0 ? q : 1;
				simSource		= "ATM";
			}
			catch (Exception ex)
			{
				simStopTicks = simTargetTicks = simQty = 0;
				simSource = "fallback";
				Print(Name + " ATM read: " + ex.Message);
			}
		}

		private double ToTicks(double value, CalculationMode mode)
		{
			double tick = Instrument.MasterInstrument.TickSize;
			double pv = Instrument.MasterInstrument.PointValue;
			switch (mode)
			{
				case CalculationMode.Ticks:
				case CalculationMode.Pips:
					return value;
				case CalculationMode.Price:
					return Math.Round(value / tick);
				case CalculationMode.Currency:
					return pv > 0 ? Math.Round(value / (pv * tick)) : double.NaN;
				default:
					return double.NaN;
			}
		}

		/// <summary>Fallback before the panel's ATM list is ready: reads the saved template XML.</summary>
		/// <summary>Reads stop / target (ticks) and quantity from a saved ATM template. False if missing or not in ticks.</summary>
		private bool ReadAtmTemplate(string template, out double stopT, out double targetT, out double qty)
		{
			stopT = targetT = qty = 0;
			if (string.IsNullOrWhiteSpace(template))
				return false;
			try
			{
				string file = Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "templates", "AtmStrategy", template + ".xml");
				if (!File.Exists(file))
					return false;
				XmlDocument doc = new XmlDocument();
				doc.Load(file);
				string mode = FirstText(doc, "CalculationMode");
				CalculationMode cm = CalculationMode.Ticks;
				if (!string.IsNullOrEmpty(mode))
					Enum.TryParse(mode, true, out cm);
				if (cm != CalculationMode.Ticks && cm != CalculationMode.Pips)
					return false;
				double s = ParseD(FirstText(doc, "StopLoss"));
				double t = ParseD(FirstText(doc, "Target"));
				double q = ParseD(FirstText(doc, "Quantity"));
				if (double.IsNaN(s) || s <= 0)
					return false;
				stopT	= s;
				targetT	= double.IsNaN(t) ? 0 : t;
				qty		= q > 0 ? q : 1;
				return true;
			}
			catch (Exception ex)
			{
				Print(Name + " ATM file read: " + ex.Message);
				return false;
			}
		}

		private void LoadSimParamsFromTemplateFile(string template)
		{
			simStopTicks = simTargetTicks = simQty = 0;
			simSource = "fallback";
			if (string.IsNullOrWhiteSpace(template))
				return;
			try
			{
				string file = Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "templates", "AtmStrategy", template + ".xml");
				if (!File.Exists(file))
					return;
				XmlDocument doc = new XmlDocument();
				doc.Load(file);
				string mode = FirstText(doc, "CalculationMode");
				double s = ParseD(FirstText(doc, "StopLoss"));
				double t = ParseD(FirstText(doc, "Target"));
				double q = ParseD(FirstText(doc, "Quantity"));
				CalculationMode cm = CalculationMode.Ticks;
				if (!string.IsNullOrEmpty(mode))
					Enum.TryParse(mode, true, out cm);
				// Instrument may not be ready yet in State.DataLoaded for Currency / Price modes.
				double st = cm == CalculationMode.Ticks || cm == CalculationMode.Pips ? s : double.NaN;
				double tt = cm == CalculationMode.Ticks || cm == CalculationMode.Pips ? t : double.NaN;
				if (double.IsNaN(st) || st <= 0)
					return;
				simStopTicks	= st;
				simTargetTicks	= double.IsNaN(tt) ? 0 : tt;
				simQty			= q > 0 ? q : 1;
				simSource		= "ATM file";
			}
			catch (Exception ex)
			{
				Print(Name + " ATM file read: " + ex.Message);
			}
		}

		private static string FirstText(XmlDocument doc, string tag)
		{
			XmlNodeList nodes = doc.GetElementsByTagName(tag);
			return nodes.Count > 0 ? nodes[0].InnerText : null;
		}

		private static double ParseD(string s)
		{
			double v;
			return !string.IsNullOrEmpty(s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
		}

		#endregion

		#region Chart drawing (signal labels + position labels)

		protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
		{
			base.OnRender(chartControl, chartScale);
			if (RenderTarget == null || ChartBars == null || IsInHitTest)
				return;
			try
			{
				if (dxFont == null)
					dxFont = new SharpDX.DirectWrite.TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Segoe UI",
						SharpDX.DirectWrite.FontWeight.Bold, SharpDX.DirectWrite.FontStyle.Normal, 11f);

				if (ShowSignalLabels)
					RenderSignals(chartControl, chartScale);
				if (ShowPositionLabels && State == State.Realtime)
					RenderPositionLabels(chartScale);
			}
			catch (Exception ex)
			{
				Print(Name + " render: " + ex.Message);
			}
		}

		public override void OnRenderTargetChanged()
		{
			base.OnRenderTargetChanged();
			foreach (SharpDX.Direct2D1.SolidColorBrush b in dxBrushes.Values)
				b.Dispose();
			dxBrushes.Clear();
		}

		private void DisposeDx()
		{
			foreach (SharpDX.Direct2D1.SolidColorBrush b in dxBrushes.Values)
				b.Dispose();
			dxBrushes.Clear();
			if (dxFont != null)
			{
				dxFont.Dispose();
				dxFont = null;
			}
		}

		private SharpDX.Direct2D1.SolidColorBrush Dx(Color c)
		{
			SharpDX.Direct2D1.SolidColorBrush b;
			if (!dxBrushes.TryGetValue(c, out b))
			{
				b = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, new SharpDX.Color(c.R, c.G, c.B, c.A));
				dxBrushes[c] = b;
			}
			return b;
		}

		private static Color ColorOf(Brush brush, Color fallback)
		{
			SolidColorBrush s = brush as SolidColorBrush;
			return s != null ? s.Color : fallback;
		}

		private static Color TextColorFor(Color fill)
		{
			double lum = 0.299 * fill.R + 0.587 * fill.G + 0.114 * fill.B;
			return lum > 150 ? Colors.Black : Colors.White;
		}

		private Color SigColor(int t)
		{
			switch (t)
			{
				case SIG_BUY:	return ColorOf(BuyColor, Colors.Lime);
				case SIG_SELL:	return ColorOf(SellColor, Colors.Red);
				case SIG_CLONG:	return ColorOf(ContLongColor, Colors.DarkGreen);
				default:		return ColorOf(ContShortColor, Colors.DarkRed);
			}
		}

		/// <summary>Draws a rounded label. align: 0 = centred on x, 1 = right edge at x. top = upper edge.</summary>
		private SharpDX.RectangleF DrawPill(string text, float x, float top, int align, Color fill, float opacity, bool outline)
		{
			using (SharpDX.DirectWrite.TextLayout layout = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory, text, dxFont, 600f, 40f))
			{
				float w = layout.Metrics.Width + 10f;
				float h = layout.Metrics.Height + 4f;
				float left = align == 0 ? x - w / 2f : x - w;
				SharpDX.RectangleF rect = new SharpDX.RectangleF(left, top, w, h);
				SharpDX.Direct2D1.RoundedRectangle rr = new SharpDX.Direct2D1.RoundedRectangle { Rect = rect, RadiusX = 4f, RadiusY = 4f };

				SharpDX.Direct2D1.SolidColorBrush fb = Dx(fill);
				SharpDX.Direct2D1.SolidColorBrush tb = Dx(TextColorFor(fill));
				float fo = fb.Opacity, to = tb.Opacity;
				fb.Opacity = opacity;
				tb.Opacity = Math.Max(opacity, 0.55f);
				RenderTarget.FillRoundedRectangle(rr, fb);
				RenderTarget.DrawTextLayout(new SharpDX.Vector2(left + 5f, top + 2f), layout, tb);
				if (outline)
					RenderTarget.DrawRoundedRectangle(rr, Dx(Colors.White), 1.5f);
				fb.Opacity = fo;
				tb.Opacity = to;
				return rect;
			}
		}

		private void RenderSignals(ChartControl cc, ChartScale cs)
		{
			bool useEma = emaOn, useMacd = macdOn, useTime = timeOn;
			int from = Math.Max(0, ChartBars.FromIndex), to = ChartBars.ToIndex;

			lock (recsLock)
			{
				for (int i = from; i <= to && i < recs.Count; i++)
				{
					BarRec r = recs[i];
					if (r == null)
						continue;
					float x = cc.GetXByBarIndex(ChartBars, i);
					float belowY = cs.GetYByValue(Math.Min(r.L, r.SL)) + 8f;
					float aboveY = cs.GetYByValue(Math.Max(r.H, r.SH)) - 8f;

					for (int t = 0; t < 4; t++)
					{
						if (!r.Pat[t])
							continue;
						bool pass = PassesFilters(r, t, useEma, useMacd, useTime);
						if (!pass && !ShowFilteredSignals)
							continue;

						float opacity = pass ? 1f : 0.3f;
						if (IsLongSig(t))
						{
							SharpDX.RectangleF rc = DrawPill(SigLabel[t], x, belowY, 0, SigColor(t), opacity, r.Entered == t);
							belowY += rc.Height + 2f;
						}
						else
						{
							float h = dxFont.FontSize + 8f;
							SharpDX.RectangleF rc = DrawPill(SigLabel[t], x, aboveY - h, 0, SigColor(t), opacity, r.Entered == t);
							aboveY -= rc.Height + 2f;
						}
					}
				}
			}
		}

		private void RenderPositionLabels(ChartScale cs)
		{
			Position pos = GetAccountPosition();
			if (pos == null)
				return;

			bool isLong	= pos.MarketPosition == MarketPosition.Long;
			double avg	= pos.AveragePrice;
			double tick	= TickSize;
			double pv	= Instrument.MasterInstrument.PointValue;
			double px	= lastPrice > 0 ? lastPrice : Bars.GetClose(Bars.Count - 1);
			float right	= (float)(ChartPanel.X + ChartPanel.W - PositionLabelGap);
			float h		= dxFont.FontSize + 8f;

			double openTicks = (px - avg) / tick * (isLong ? 1 : -1);
			double openUsd = openTicks * tick * pv * pos.Quantity;
			string posText = (isLong ? "LONG " : "SHORT ") + pos.Quantity + "   " + SignedTicks(openTicks) + "   " + Money(openUsd);
			DrawPill(posText, right, cs.GetYByValue(avg) - h / 2f, 1, openUsd >= 0 ? Color.FromRgb(16, 150, 90) : Color.FromRgb(200, 40, 40), 1f, false);

			foreach (Order o in WorkingExitOrders(isLong, true))
			{
				double t = (o.StopPrice - avg) / tick * (isLong ? 1 : -1);
				string txt = "SL   " + SignedTicks(t) + "   " + Money(t * tick * pv * o.Quantity);
				DrawPill(txt, right, cs.GetYByValue(o.StopPrice) - h / 2f, 1, Color.FromRgb(200, 40, 40), 1f, false);
			}
			foreach (Order o in WorkingExitOrders(isLong, false))
			{
				double t = (o.LimitPrice - avg) / tick * (isLong ? 1 : -1);
				string txt = "TP   " + SignedTicks(t) + "   " + Money(t * tick * pv * o.Quantity);
				DrawPill(txt, right, cs.GetYByValue(o.LimitPrice) - h / 2f, 1, Color.FromRgb(16, 150, 90), 1f, false);
			}
		}

		private static string SignedTicks(double t)
		{
			return (t >= 0 ? "+" : "") + t.ToString("0", CultureInfo.InvariantCulture) + "t";
		}

		#endregion

		#region Panel (right side of the chart)

		private Grid chartGrid;
		private Border panelRoot;
		private int panelColumn = -1;
		private DispatcherTimer panelTimer, atmRestoreTimer;
		private global::NinjaTrader.Gui.NinjaScript.AtmStrategy.AtmStrategySelector atmSelector;
		private bool atmFilling;
		private TextBlock txtAccount, txtPnl, txtUnreal, txtPos, txtMacd, txtWindow, txtStatus, txtLimits, txtHalt, txtTestHeader, txtStart, txtEnd, txtMaxProfit, txtMaxLoss;
		private Border haltBox;
		private readonly Border[] btnSig = new Border[4];
		private Border btnConf, btnRev, btnEma, btnMacd, btnTime, btnTrail, btnFlatten;
		private Grid testGrid;
		private int shownTestVersion = -1;
		private double ui = 1.0;

		private static readonly Color PanelBg	= Color.FromRgb(24, 24, 24);
		private static readonly Color OffBg		= Color.FromRgb(70, 70, 70);
		private static readonly Color Accent	= Color.FromRgb(30, 200, 220);

		private static SolidColorBrush Frozen(Color c)
		{
			SolidColorBrush b = new SolidColorBrush(c);
			b.Freeze();
			return b;
		}

		private void AddPanel()
		{
			try
			{
				if (panelRoot != null || ChartControl == null)
					return;

				ui = Math.Max(0.6, Math.Min(2.0, PanelScale));
				double width = Math.Max(220, Math.Min(600, PanelWidth)) * ui;

				StackPanel root = new StackPanel();

				// ---- Header: PAAF / account / total PnL ----
				LinearGradientBrush grad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
				grad.GradientStops.Add(new GradientStop(Color.FromRgb(90, 235, 245), 0.0));
				grad.GradientStops.Add(new GradientStop(Color.FromRgb(30, 200, 220), 0.45));
				grad.GradientStops.Add(new GradientStop(Color.FromRgb(10, 150, 170), 1.0));
				grad.Freeze();

				StackPanel title = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
				title.Children.Add(new TextBlock { Text = "PAAF", FontSize = 26 * ui, FontWeight = FontWeights.Bold, Foreground = Brushes.Black });
				title.Children.Add(new TextBlock { Text = "v" + Version, FontSize = 11 * ui, FontWeight = FontWeights.Bold, Foreground = Brushes.Black,
					VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(5 * ui, 0, 0, 5 * ui) });

				txtAccount = new TextBlock { Text = Account != null ? Account.Name : "", FontSize = 11 * ui, FontWeight = FontWeights.SemiBold,
					Foreground = Frozen(Color.FromRgb(10, 40, 48)), HorizontalAlignment = HorizontalAlignment.Center };

				StackPanel headStack = new StackPanel();
				headStack.Children.Add(title);
				headStack.Children.Add(txtAccount);
				root.Children.Add(new Border { Background = grad, BorderBrush = Frozen(Color.FromRgb(150, 245, 250)), BorderThickness = new Thickness(0, 1, 0, 2),
					Padding = new Thickness(8 * ui, 4 * ui, 8 * ui, 5 * ui), Child = headStack });

				StackPanel pnlStack = new StackPanel { Margin = new Thickness(0, 6 * ui, 0, 6 * ui) };
				pnlStack.Children.Add(new TextBlock { Text = "TOTAL PnL", FontSize = 10 * ui, FontWeight = FontWeights.Bold, Foreground = Frozen(Color.FromRgb(170, 170, 170)), HorizontalAlignment = HorizontalAlignment.Center });
				txtPnl = new TextBlock { Text = "$0.00", FontSize = 24 * ui, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Consolas"), Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center };
				txtUnreal = new TextBlock { Text = "Unrealized: $0.00", FontSize = 12 * ui, FontFamily = new FontFamily("Consolas"), Foreground = Frozen(Color.FromRgb(210, 210, 210)), HorizontalAlignment = HorizontalAlignment.Center };
				txtPos = new TextBlock { Text = "FLAT", FontSize = 11 * ui, Foreground = Frozen(Color.FromRgb(170, 170, 170)), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2 * ui, 0, 0) };
				pnlStack.Children.Add(txtPnl);
				pnlStack.Children.Add(txtUnreal);
				pnlStack.Children.Add(txtPos);
				root.Children.Add(pnlStack);

				// ---- Signals ----
				StackPanel sec = Section(root, "SIGNALS  (Off / Single / Repeat)");
				Grid sg = Columns(2);
				for (int t = 0; t < 4; t++)
				{
					int type = t;
					btnSig[t] = MakeBtn(SigName[t] + " Off", delegate { CycleArm(type); });
					Grid.SetRow(btnSig[t], t / 2);
					Grid.SetColumn(btnSig[t], t % 2);
					sg.Children.Add(btnSig[t]);
				}
				sg.RowDefinitions.Add(new RowDefinition());
				sg.RowDefinitions.Add(new RowDefinition());
				sec.Children.Add(sg);
				btnConf = MakeBtn("Confirmation Off", delegate { confCount = (confCount + 1) % 4; OnUiChanged(true); });
				sec.Children.Add(btnConf);
				btnRev = MakeBtn("Reverse Off", delegate { reverseOn = !reverseOn; OnUiChanged(true); });
				sec.Children.Add(btnRev);

				// ---- Filters ----
				sec = Section(root, "FILTERS");
				Grid fg = Columns(3);
				btnEma	= MakeBtn("EMA", delegate { emaOn = !emaOn; OnUiChanged(true); });
				btnMacd	= MakeBtn("MACD", delegate { macdOn = !macdOn; OnUiChanged(true); });
				btnTime	= MakeBtn("TIME", delegate { timeOn = !timeOn; OnUiChanged(true); });
				Grid.SetColumn(btnEma, 0); Grid.SetColumn(btnMacd, 1); Grid.SetColumn(btnTime, 2);
				fg.Children.Add(btnEma); fg.Children.Add(btnMacd); fg.Children.Add(btnTime);
				sec.Children.Add(fg);
				txtMacd = InfoLine("MACD 0-100: -");
				txtMacd.FontWeight = FontWeights.Bold;
				sec.Children.Add(txtMacd);
				sec.Children.Add(TimeStepRow("Start", true));
				sec.Children.Add(TimeStepRow("End", false));
				txtWindow = InfoLine("");
				sec.Children.Add(txtWindow);

				// ---- Order ----
				sec = Section(root, "ORDER");
				sec.Children.Add(InfoLine("ATM template (entry on candle close)"));
				atmSelector = new global::NinjaTrader.Gui.NinjaScript.AtmStrategy.AtmStrategySelector();
				atmSelector.AtmStrategySelectionMode = AtmStrategySelectionMode.KeepSelectedAtmStrategyTemplateOnOrderSubmission;
				atmSelector.FontSize = 11 * ui;
				atmSelector.Margin = new Thickness(0, 2 * ui, 0, 3 * ui);
				atmSelector.Loaded += OnAtmSelectorLoaded;
				atmSelector.SelectionChanged += OnAtmSelectionChanged;
				sec.Children.Add(atmSelector);
				btnFlatten = MakeBtn("FLATTEN", delegate { OnDataThread(delegate { pending.Clear(); CancelReverse(null); FlattenInstrument(); SetStatus("Flatten (panel)"); }); });
				SetBtn(btnFlatten, "FLATTEN", Color.FromRgb(200, 30, 30), Colors.White);
				sec.Children.Add(btnFlatten);

				// ---- Trail ----
				sec = Section(root, "TRAIL STOP");
				btnTrail = MakeBtn("Trail: Off", delegate { trailMode = (trailMode + 1) % 6; OnUiChanged(true); });
				sec.Children.Add(btnTrail);

				// ---- Limits ----
				sec = Section(root, "DAILY PROFIT / LOSS  (0 = off)");
				sec.Children.Add(MoneyStepRow("Profit", true));
				sec.Children.Add(MoneyStepRow("Loss", false));
				txtLimits = InfoLine("");
				sec.Children.Add(txtLimits);
				txtHalt = new TextBlock { FontSize = 12 * ui, FontWeight = FontWeights.Bold, Foreground = Brushes.White, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
				haltBox = new Border { Child = txtHalt, Padding = new Thickness(4 * ui), Margin = new Thickness(0, 3 * ui, 0, 0), Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(3) };
				sec.Children.Add(haltBox);

				// ---- Chart test ----
				sec = Section(root, "CHART TEST  (signals on this chart)");
				txtTestHeader = InfoLine("Calculating...");
				sec.Children.Add(txtTestHeader);
				testGrid = new Grid { Margin = new Thickness(0, 3 * ui, 0, 0) };
				testGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
				testGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				testGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
				testGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
				sec.Children.Add(testGrid);
				TextBlock note = InfoLine("Approximate: entries at candle close; if stop and target are both inside one candle, the stop counts. Reverse: the opposite signal closes the trade at its candle close. ATM auto-breakeven / auto-trail are not simulated.");
				note.FontStyle = FontStyles.Italic;
				note.Foreground = Frozen(Color.FromRgb(130, 130, 130));
				sec.Children.Add(note);

				// ---- Optimizer ----
				BuildOptimizerSection(Section(root, "OPTIMIZER  (best stop / target)"));

				// ---- Trades of one ATM ----
				BuildTradesSection(Section(root, "TRADES  (one ATM, every trade)"));

				// ---- Status ----
				sec = Section(root, "STATUS");
				txtStatus = InfoLine("");
				txtStatus.Foreground = Frozen(Color.FromRgb(255, 200, 100));
				sec.Children.Add(txtStatus);

				ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = root };
				panelRoot = new Border { Background = Frozen(PanelBg), BorderBrush = Frozen(Color.FromRgb(60, 60, 60)), BorderThickness = new Thickness(1, 0, 0, 0), Width = width, Child = scroll };

				chartGrid = FindChartGrid();
				if (chartGrid != null)
				{
					panelColumn = chartGrid.ColumnDefinitions.Count;
					chartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
					Grid.SetColumn(panelRoot, panelColumn);
					Grid.SetRowSpan(panelRoot, Math.Max(1, chartGrid.RowDefinitions.Count));
					chartGrid.Children.Add(panelRoot);
				}
				else
				{
					panelRoot.HorizontalAlignment = HorizontalAlignment.Right;
					UserControlCollection.Add(panelRoot);
				}

				panelTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
				panelTimer.Tick += OnPanelTimer;
				panelTimer.Start();
				RefreshPanel();
			}
			catch (Exception ex)
			{
				Print(Name + " panel error: " + ex.Message);
			}
		}

		private void RemovePanel()
		{
			try
			{
				if (panelTimer != null)
				{
					panelTimer.Stop();
					panelTimer.Tick -= OnPanelTimer;
					panelTimer = null;
				}
				if (atmRestoreTimer != null)
				{
					atmRestoreTimer.Stop();
					atmRestoreTimer = null;
				}
				if (atmSelector != null)
				{
					atmSelector.Loaded -= OnAtmSelectorLoaded;
					atmSelector.SelectionChanged -= OnAtmSelectionChanged;
					try { atmSelector.Cleanup(); } catch { }
					atmSelector = null;
				}
				if (panelRoot != null)
				{
					if (chartGrid != null)
					{
						chartGrid.Children.Remove(panelRoot);
						if (panelColumn >= 0 && panelColumn < chartGrid.ColumnDefinitions.Count)
							chartGrid.ColumnDefinitions.RemoveAt(panelColumn);
					}
					else if (UserControlCollection.Contains(panelRoot))
						UserControlCollection.Remove(panelRoot);
				}
				panelRoot = null;
				chartGrid = null;
				panelColumn = -1;
			}
			catch (Exception ex)
			{
				Print(Name + " remove panel: " + ex.Message);
			}
		}

		private Grid FindChartGrid()
		{
			try
			{
				DependencyObject d = ChartControl;
				for (int i = 0; d != null && i < 20; i++)
				{
					d = VisualTreeHelper.GetParent(d);
					Grid g = d as Grid;
					if (g != null && g.ColumnDefinitions.Count >= 1 && g.ActualWidth > 400)
						return g;
				}
			}
			catch { }
			return null;
		}

		private StackPanel Section(StackPanel root, string header)
		{
			StackPanel s = new StackPanel { Margin = new Thickness(6 * ui, 4 * ui, 6 * ui, 4 * ui) };
			s.Children.Add(new TextBlock { Text = header, FontSize = 10.5 * ui, FontWeight = FontWeights.Bold, Foreground = Frozen(Accent), Margin = new Thickness(0, 2 * ui, 0, 3 * ui) });
			root.Children.Add(new Border { BorderBrush = Frozen(Color.FromRgb(50, 50, 50)), BorderThickness = new Thickness(0, 1, 0, 0), Child = s });
			return s;
		}

		private Grid Columns(int n)
		{
			Grid g = new Grid();
			for (int i = 0; i < n; i++)
				g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			return g;
		}

		private TextBlock InfoLine(string text)
		{
			return new TextBlock { Text = text, FontSize = 11 * ui, Foreground = Frozen(Color.FromRgb(210, 210, 210)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2 * ui, 0, 0) };
		}

		private Border MakeBtn(string text, Action onClick)
		{
			TextBlock tb = new TextBlock { Text = text, FontSize = 11.5 * ui, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center,
				TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
			Border b = new Border { Child = tb, Margin = new Thickness(1.5 * ui), Padding = new Thickness(3 * ui, 6 * ui, 3 * ui, 6 * ui), CornerRadius = new CornerRadius(3),
				BorderThickness = new Thickness(1), Cursor = Cursors.Hand };
			b.MouseLeftButtonUp += delegate(object s, System.Windows.Input.MouseButtonEventArgs e)
			{
				e.Handled = true;
				try { onClick(); RefreshPanel(); }
				catch (Exception ex) { Print(Name + " button: " + ex.Message); }
			};
			SetBtn(b, text, OffBg, Colors.White);
			return b;
		}

		private static void SetBtn(Border b, string text, Color bg, Color fg)
		{
			if (b == null)
				return;
			TextBlock tb = b.Child as TextBlock;
			if (tb != null)
			{
				if (tb.Text != text) tb.Text = text;
				tb.Foreground = Frozen(fg);
			}
			b.Background = Frozen(bg);
			b.BorderBrush = Frozen(Color.FromArgb(160, 255, 255, 255));
		}

		/// <summary>One line of the time window: label, -1h, -15m, time, +15m, +1h.</summary>
		private Grid TimeStepRow(string label, bool isStart)
		{
			Grid g = new Grid { Margin = new Thickness(0, 2 * ui, 0, 0) };
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

			TextBlock name = InfoLine(label);
			name.VerticalAlignment = VerticalAlignment.Center;
			Grid.SetColumn(name, 0);
			g.Children.Add(name);

			TextBlock value = new TextBlock { FontSize = 12 * ui, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Consolas"), Foreground = Brushes.White,
				HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
			Grid.SetColumn(value, 3);
			g.Children.Add(value);
			if (isStart) txtStart = value; else txtEnd = value;

			int[] steps = { -60, -15, 15, 60 };
			string[] texts = { "-1h", "-15", "+15", "+1h" };
			int[] cols = { 1, 2, 4, 5 };
			for (int k = 0; k < 4; k++)
			{
				int step = steps[k];
				Border b = MakeBtn(texts[k], delegate { StepTime(isStart, step); });
				b.Padding = new Thickness(1 * ui, 3 * ui, 1 * ui, 3 * ui);
				TextBlock bt = b.Child as TextBlock;
				if (bt != null) bt.FontSize = 10 * ui;
				Grid.SetColumn(b, cols[k]);
				g.Children.Add(b);
			}
			return g;
		}

		/// <summary>Moves the start or end of the time window; takes effect from the next candle and re-runs the chart test.</summary>
		private void StepTime(bool isStart, int minutes)
		{
			TimeSpan t;
			string cur = isStart ? StartTime : EndTime;
			if (!TimeSpan.TryParse(cur, CultureInfo.InvariantCulture, out t))
				t = isStart ? TimeSpan.Zero : new TimeSpan(17, 0, 0);
			int total = ((int)t.TotalMinutes + minutes) % 1440;
			if (total < 0) total += 1440;
			string text = (total / 60).ToString("00") + ":" + (total % 60).ToString("00");
			if (isStart) StartTime = text; else EndTime = text;
			SetStatus("Time window " + StartTime + " - " + EndTime + (timeOn ? "" : " (TIME filter is off)"));
			OnUiChanged(true);
		}

		/// <summary>One line of the daily limits: label, -100, -25, value, +25, +100 ($).</summary>
		private Grid MoneyStepRow(string label, bool isProfit)
		{
			Grid g = new Grid { Margin = new Thickness(0, 2 * ui, 0, 0) };
			double[] widths = { 1.2, 1, 1, 1.6, 1, 1 };
			foreach (double w in widths)
				g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });

			TextBlock name = InfoLine(label);
			name.VerticalAlignment = VerticalAlignment.Center;
			Grid.SetColumn(name, 0);
			g.Children.Add(name);

			TextBlock value = new TextBlock { FontSize = 12 * ui, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Consolas"),
				Foreground = isProfit ? Brushes.LimeGreen : Frozen(Color.FromRgb(240, 90, 90)),
				HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
			Grid.SetColumn(value, 3);
			g.Children.Add(value);
			if (isProfit) txtMaxProfit = value; else txtMaxLoss = value;

			int[] steps = { -100, -25, 25, 100 };
			string[] texts = { "-100", "-25", "+25", "+100" };
			int[] cols = { 1, 2, 4, 5 };
			for (int k = 0; k < 4; k++)
			{
				int step = steps[k];
				Border b = MakeBtn(texts[k], delegate { StepLimit(isProfit, step); });
				b.Padding = new Thickness(1 * ui, 3 * ui, 1 * ui, 3 * ui);
				TextBlock bt = b.Child as TextBlock;
				if (bt != null) bt.FontSize = 10 * ui;
				Grid.SetColumn(b, cols[k]);
				g.Children.Add(b);
			}
			return g;
		}

		/// <summary>Changes the daily profit target / loss limit from the panel. If trading was halted and the new limits are no longer reached, trading resumes.</summary>
		private void StepLimit(bool isProfit, int dollars)
		{
			if (isProfit) MaxProfit = Math.Max(0, MaxProfit + dollars);
			else MaxLoss = Math.Max(0, MaxLoss + dollars);

			if (halted)
			{
				double pnl = SessionPnl();
				bool stillHit = (MaxProfit > 0 && pnl >= MaxProfit) || (MaxLoss > 0 && pnl <= -MaxLoss);
				if (!stillHit)
				{
					halted = false;
					haltReason = "";
					SetStatus("Daily limits changed - trading resumed (re-arm the signals you want)");
				}
			}
			SetStatus("Daily profit " + (MaxProfit > 0 ? Money(MaxProfit) : "off") + " / daily loss " + (MaxLoss > 0 ? Money(MaxLoss) : "off"));
			OnUiChanged(true);
		}

		private static string NormTime(string s)
		{
			TimeSpan t;
			return TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out t) ? t.ToString(@"hh\:mm") : "--:--";
		}

		private void CycleArm(int t)
		{
			PAAFArm a = arm[t];
			arm[t] = a == PAAFArm.Off ? PAAFArm.Single : (a == PAAFArm.Single ? PAAFArm.Repeat : PAAFArm.Off);
		}

		/// <summary>A filter / confirmation / trail button changed: re-run the chart test and redraw the labels.</summary>
		private void OnUiChanged(bool rerunTest)
		{
			if (rerunTest)
				OnDataThread(RunTest);
			ForceRefresh();
		}

		private void OnPanelTimer(object sender, EventArgs e)
		{
			RefreshPanel();
		}

		private void RefreshPanel()
		{
			if (panelRoot == null)
				return;
			try
			{
				// Header.
				if (Account != null)
				{
					Currency cur = Account.Denomination;
					double pnl = SessionPnl();
					double unreal = Account.Get(AccountItem.UnrealizedProfitLoss, cur);
					txtAccount.Text = Account.Name;
					txtPnl.Text = Money(pnl);
					txtPnl.Foreground = pnl > 0 ? Brushes.LimeGreen : (pnl < 0 ? Frozen(Color.FromRgb(240, 60, 60)) : Brushes.White);
					txtUnreal.Text = "Unrealized: " + Money(unreal);
				}
				Position pos = GetAccountPosition();
				txtPos.Text = pos == null ? "FLAT" : (pos.MarketPosition.ToString().ToUpper() + " " + pos.Quantity + " @ " + FormatPrice(pos.AveragePrice));

				// Signal buttons.
				for (int t = 0; t < 4; t++)
				{
					PAAFArm a = arm[t];
					if (a == PAAFArm.Off)
						SetBtn(btnSig[t], SigName[t] + " Off", OffBg, Color.FromRgb(200, 200, 200));
					else
					{
						Color c = SigColor(t);
						SetBtn(btnSig[t], (a == PAAFArm.Single ? "Single " : "Repeat ") + SigName[t], c, TextColorFor(c));
					}
				}
				int cc = confCount;
				SetBtn(btnConf, cc == 0 ? "Confirmation candles: Off" : ("Confirmation candles: " + cc), cc == 0 ? OffBg : Color.FromRgb(106, 90, 205), Colors.White);
				bool rv = reverseOn;
				SetBtn(btnRev, rv ? "Reverse on opposite signal: ON" : "Reverse on opposite signal: Off", rv ? Color.FromRgb(200, 120, 0) : OffBg, Colors.White);

				// Filters.
				SetBtn(btnEma, "EMA " + (emaOn ? "ON" : "OFF"), emaOn ? Color.FromRgb(20, 140, 160) : OffBg, Colors.White);
				SetBtn(btnMacd, "MACD " + (macdOn ? "ON" : "OFF"), macdOn ? Color.FromRgb(20, 140, 160) : OffBg, Colors.White);
				SetBtn(btnTime, "TIME " + (timeOn ? "ON" : "OFF"), timeOn ? Color.FromRgb(20, 140, 160) : OffBg, Colors.White);

				BarRec lr = lastRec;
				if (lr != null)
				{
					string zone = lr.Macd >= MacdHighLevel ? "Short zone" : (lr.Macd <= MacdLowLevel ? "Long zone" : "No zone");
					txtMacd.Text = "MACD 0-100: " + lr.Macd.ToString("0", CultureInfo.InvariantCulture) + "  -  " + zone + (macdOn ? "" : " (filter off)");
					txtMacd.Foreground = lr.Macd >= MacdHighLevel ? Frozen(Color.FromRgb(240, 70, 70)) : (lr.Macd <= MacdLowLevel ? Brushes.LimeGreen : Frozen(Color.FromRgb(200, 200, 200)));
				}
				txtWindow.Text = "EMA " + EmaPeriod + "  |  MACD " + MacdFast + "," + MacdSlow + "," + MacdSmooth + " / " + MacdLookback
					+ " (short >= " + MacdHighLevel + ", long <= " + MacdLowLevel + ")";
				txtStart.Text = NormTime(StartTime);
				txtEnd.Text = NormTime(EndTime);

				// Trail.
				int tm = trailMode;
				SetBtn(btnTrail, "Trail: " + TrailLabel(tm), tm == 0 ? OffBg : Color.FromRgb(20, 140, 160), Colors.White);

				// Limits.
				txtMaxProfit.Text = MaxProfit > 0 ? Money(MaxProfit) : "Off";
				txtMaxLoss.Text = MaxLoss > 0 ? "-" + Money(MaxLoss) : "Off";
				txtLimits.Text = "Today on the account: " + (Account != null ? Money(SessionPnl()) : "-")
					+ "\nWhen reached: flatten, stop trading until the next session. Also used by the chart test and the optimizer.";
				if (halted)
				{
					txtHalt.Text = haltReason.ToUpper() + " HIT\nTRADING HALTED";
					haltBox.Background = Frozen(haltReason == "Max Profit" ? Color.FromRgb(0, 100, 0) : Color.FromRgb(139, 0, 0));
					haltBox.Visibility = Visibility.Visible;
				}
				else
					haltBox.Visibility = Visibility.Collapsed;

				// Status.
				string pend = "";
				try { pend = string.Join(", ", pending.ToList().Select(p => SigName[p.Type] + " (" + p.Remaining + " more)")); } catch { }
				txtStatus.Text = (string.IsNullOrEmpty(pend) ? "" : "Waiting: " + pend + "\n") + statusText;

				// Chart test.
				if (shownTestVersion != testVersion)
				{
					shownTestVersion = testVersion;
					RenderTestGrid();
				}

				RefreshOptimizer();
				RefreshTrades();
			}
			catch (Exception ex)
			{
				Print(Name + " panel refresh: " + ex.Message);
			}
		}

		private void RenderTestGrid()
		{
			TestRow[] rows = testRows;
			if (rows == null || testGrid == null)
				return;

			double stopT = simStopTicks > 0 ? simStopTicks : TestStopTicks;
			double tgtT = simTargetTicks > 0 ? simTargetTicks : TestTargetTicks;
			double qty = simQty > 0 ? simQty : TestQuantity;
			txtTestHeader.Text = testCandles + " candles   SL " + stopT + "t   TP " + (tgtT > 0 ? tgtT + "t" : "none") + "   x" + qty
				+ "\nfrom " + (simSource == "ATM" || simSource == "ATM file" ? "ATM template" : (simSource.StartsWith("Optimizer") ? simSource : "fallback settings"))
				+ "   |   Conf " + confCount + "   Rev " + (reverseOn ? "on" : "off") + "   Trail " + TrailLabel(trailMode)
				+ "\nDaily profit " + (MaxProfit > 0 ? Money(MaxProfit) : "off") + "   Daily loss " + (MaxLoss > 0 ? Money(MaxLoss) : "off");

			testGrid.Children.Clear();
			testGrid.RowDefinitions.Clear();
			string[] head = { "Pattern", "Trades", "Win %", "Net" };
			AddRow(0, head, Color.FromRgb(150, 150, 150), true, null);

			for (int k = 0; k < rows.Length; k++)
			{
				TestRow r = rows[k];
				bool combined = TestSig[k] < 0;
				string win = r.Trades > 0 ? (100.0 * r.Wins / r.Trades).ToString("0", CultureInfo.InvariantCulture) + "%" : "-";
				string[] cells = { TestNames[k], r.Trades.ToString(), win, r.Trades > 0 ? Money(r.Net) : "-" };
				AddRow(k + 1, cells, Color.FromRgb(220, 220, 220), combined, combined ? (Color?)null : SigColor(TestSig[k]));
				TextBlock net = testGrid.Children[testGrid.Children.Count - 1] as TextBlock;
				if (net != null && r.Trades > 0)
					net.Foreground = r.Net >= 0 ? Brushes.LimeGreen : Frozen(Color.FromRgb(240, 70, 70));
			}

			testGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			TextBlock pfLine = new TextBlock { Text = "BUY+SELL = Buy Long + Sell Short, C-L+C-S = Continue Long + Continue Short, ALL = all 4 patterns; one trade at a time.\nProfit factor  BUY+SELL: "
					+ ProfitFactor(rows[2]) + "   C-L+C-S: " + ProfitFactor(rows[5]) + "   ALL: " + ProfitFactor(rows[ROW_ALL])
					+ ((MaxProfit > 0 || MaxLoss > 0) ? "\nDays stopped (BUY+SELL): " + rows[2].ProfitDays + " at the profit target, " + rows[2].LossDays + " at the loss limit, of " + rows[2].Days + " sessions." : ""),
				FontSize = 10.5 * ui, Foreground = Frozen(Color.FromRgb(170, 170, 170)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3 * ui, 0, 0) };
			Grid.SetRow(pfLine, rows.Length + 1);
			Grid.SetColumnSpan(pfLine, 4);
			testGrid.Children.Add(pfLine);
		}

		private static string ProfitFactor(TestRow r)
		{
			if (r.GrossLoss > 0)
				return (r.GrossWin / r.GrossLoss).ToString("0.00", CultureInfo.InvariantCulture);
			return r.GrossWin > 0 ? "inf" : "-";
		}

		private void AddRow(int row, string[] cells, Color fg, bool bold, Color? marker)
		{
			testGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			for (int c = 0; c < cells.Length; c++)
			{
				TextBlock tb = new TextBlock
				{
					Text = cells[c],
					FontSize = 11 * ui,
					FontFamily = new FontFamily("Consolas"),
					FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
					Foreground = Frozen(c == 0 && marker.HasValue ? marker.Value : fg),
					HorizontalAlignment = c == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
					Margin = new Thickness(0, 1 * ui, 0, 1 * ui)
				};
				if (c == 0 && marker.HasValue && marker.Value.R + marker.Value.G + marker.Value.B < 200)
					tb.Foreground = Frozen(Color.FromRgb((byte)Math.Min(255, marker.Value.R + 90), (byte)Math.Min(255, marker.Value.G + 90), (byte)Math.Min(255, marker.Value.B + 90)));
				Grid.SetRow(tb, row);
				Grid.SetColumn(tb, c);
				testGrid.Children.Add(tb);
			}
		}

		#region ATM selector

		private void OnAtmSelectorLoaded(object sender, RoutedEventArgs e)
		{
			if (atmSelector == null || Account == null)
				return;
			atmFilling = true;
			try
			{
				atmSelector.SetValue(global::NinjaTrader.Gui.NinjaScript.AtmStrategy.AtmStrategySelector.InstrumentProperty, Instrument);
				if (atmSelector.GetValue(global::NinjaTrader.Gui.NinjaScript.AtmStrategy.AtmStrategySelector.AccountProperty) == Account)
					atmSelector.SetValue(global::NinjaTrader.Gui.NinjaScript.AtmStrategy.AtmStrategySelector.AccountProperty, null);
				atmSelector.SetValue(global::NinjaTrader.Gui.NinjaScript.AtmStrategy.AtmStrategySelector.AccountProperty, Account);
			}
			catch (Exception ex)
			{
				Print(Name + " ATM selector: " + ex.Message);
			}
			finally
			{
				atmFilling = false;
			}
			RestoreAtmSelection();
		}

		/// <summary>Selects the saved template in the list once it has filled (it fills asynchronously).</summary>
		private void RestoreAtmSelection()
		{
			if (atmSelector == null || string.IsNullOrWhiteSpace(liveTemplate))
				return;
			if (atmRestoreTimer != null)
				atmRestoreTimer.Stop();

			int attempts = 0;
			atmRestoreTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
			atmRestoreTimer.Tick += delegate
			{
				try
				{
					if (atmSelector == null || ++attempts > 20)
					{
						atmRestoreTimer.Stop();
						return;
					}
					AtmStrategy sel = atmSelector.SelectedAtmStrategy;
					if (sel != null && string.Equals(sel.DisplayName, liveTemplate, StringComparison.OrdinalIgnoreCase))
					{
						atmRestoreTimer.Stop();
						LoadSimParamsFromAtm(sel);
						OnDataThread(RunTest);
						return;
					}
					foreach (object item in atmSelector.Items)
					{
						AtmStrategy a = item as AtmStrategy;
						if (a != null && string.Equals(a.DisplayName, liveTemplate, StringComparison.OrdinalIgnoreCase))
						{
							atmSelector.SelectedItem = a;		// fires OnAtmSelectionChanged
							atmRestoreTimer.Stop();
							return;
						}
					}
				}
				catch
				{
					atmRestoreTimer.Stop();
				}
			};
			atmRestoreTimer.Start();
		}

		private void OnAtmSelectionChanged(object sender, SelectionChangedEventArgs e)
		{
			try
			{
				if (atmSelector == null || atmFilling)
					return;
				AtmStrategy sel = atmSelector.SelectedAtmStrategy;
				if (sel == null)
					return;
				string name = sel.DisplayName;
				if (!string.IsNullOrEmpty(name) && name != liveTemplate)
				{
					if (!PAAFAtmTemplateConverter.ListTemplates().Contains(name))
					{
						SetStatus("'" + name + "' is not a saved ATM template - save it first");
						return;
					}
					liveTemplate = name;
					AtmTemplate = name;
					SetStatus("ATM template: " + name);
				}
				LoadSimParamsFromAtm(sel);
				OnDataThread(RunTest);
			}
			catch (Exception ex)
			{
				Print(Name + " ATM selection: " + ex.Message);
			}
		}

		#endregion

		#endregion

		#region Optimizer

		private class OptResult
		{
			public double Stop, Target;
			public double DayProfit, DayLoss;		// daily limits used in this combination (0 = off)
			public TestRow Train, Test;
		}

		private volatile bool optRunning;
		private volatile int optVersion;
		private int shownOptVersion = -1;
		private List<OptResult> optAll;			// every combination of the last run
		private List<OptResult> optTop;			// best 5 under the current ranking
		private List<OptResult> optRanked;		// every eligible combination, in ranking order
		private OptResult optCurrent;			// the chart test's own SL / TP, simulated with the same settings
		private bool optHasTest;				// the last run had a test part
		private int optMinTradesUsed;
		private int optRankMode;				// 0 weakest PF of both parts, 1 total net, 2 train PF, 3 test net, 4 net per $ of drawdown
		private int optKind;					// what the next run searches: 0 SL / TP grid, 1 daily profit / loss grid
		private int optRunKind;					// what the last run searched
		private bool optHideTestLoss = true;	// leave out combinations whose test part lost money
		private string optRankInfo = "";
		private readonly object optLock = new object();
		private static readonly string[] OptRankNames = { "Weakest PF of both parts", "Total net (train + test)", "Train PF only", "Test net", "Net per $ of drawdown" };
		private static readonly string[] OptKindNames = { "Search: stop / target", "Search: daily profit / loss" };
		private string optInfo = "Pick a row and press Run.";
		private int optRow = 2;					// index into TestMasks / TestNames - default BUY+SELL
		private string optLastFile;
		private string optRunDesc = "";

		private Border btnOptKind, btnOptRow, btnOptRun, btnOptExport, btnOptFolder, btnOptUseAtm, btnOptRank, btnOptHide;
		private TextBlock txtOptInfo;
		private StackPanel optList;

		private void BuildOptimizerSection(StackPanel sec)
		{
			btnOptKind = MakeBtn("", delegate { optKind = (optKind + 1) % OptKindNames.Length; });
			sec.Children.Add(btnOptKind);

			btnOptRow = MakeBtn("", delegate { optRow = (optRow + 1) % TestMasks.Length; });
			sec.Children.Add(btnOptRow);

			btnOptRun = MakeBtn("RUN OPTIMIZER", delegate { StartOptimizer(); });
			sec.Children.Add(btnOptRun);

			Grid rg = Columns(2);
			btnOptRank = MakeBtn("", delegate { optRankMode = (optRankMode + 1) % OptRankNames.Length; RankOptimizer(); });
			btnOptHide = MakeBtn("", delegate { optHideTestLoss = !optHideTestLoss; RankOptimizer(); });
			Grid.SetColumn(btnOptRank, 0); Grid.SetColumn(btnOptHide, 1);
			rg.Children.Add(btnOptRank); rg.Children.Add(btnOptHide);
			sec.Children.Add(rg);

			txtOptInfo = InfoLine("");
			sec.Children.Add(txtOptInfo);

			optList = new StackPanel { Margin = new Thickness(0, 3 * ui, 0, 3 * ui) };
			sec.Children.Add(optList);

			Grid g = Columns(3);
			btnOptExport	= MakeBtn("Export CSV", delegate { ExportOptimizer(); });
			btnOptFolder	= MakeBtn("Open folder", delegate { OpenExportFolder(); });
			btnOptUseAtm	= MakeBtn("Use ATM", delegate { UseAtmForTest(); });
			Grid.SetColumn(btnOptExport, 0); Grid.SetColumn(btnOptFolder, 1); Grid.SetColumn(btnOptUseAtm, 2);
			g.Children.Add(btnOptExport); g.Children.Add(btnOptFolder); g.Children.Add(btnOptUseAtm);
			sec.Children.Add(g);

			TextBlock note = InfoLine("Train = older part of the candles, Test = recent part. 'Weakest PF' ranks a combination by the worse of its two profit factors, "
				+ "so it favours combinations that work in both parts. The first card is always your current setting for comparison. "
				+ "Stop / target: 'Use' puts it in the chart test - to trade it, change your ATM template. "
				+ "Daily profit / loss: searched with the chart test's SL / TP; 'Use' sets the panel's daily limits (live too).");
			note.FontStyle = FontStyles.Italic;
			note.Foreground = Frozen(Color.FromRgb(130, 130, 130));
			sec.Children.Add(note);
		}

		private void RefreshOptimizer()
		{
			if (btnOptRow == null)
				return;
			SetBtn(btnOptKind, OptKindNames[optKind] + "   (click to change)", optKind == 1 ? Color.FromRgb(106, 90, 205) : Color.FromRgb(45, 45, 60), Colors.White);
			SetBtn(btnOptRow, "Signals: " + TestNames[optRow] + "   (click to change)", Color.FromRgb(45, 45, 60), Colors.White);
			SetBtn(btnOptRun, optRunning ? "RUNNING..." : "RUN OPTIMIZER", optRunning ? OffBg : Color.FromRgb(20, 140, 160), Colors.White);
			SetBtn(btnOptExport, "Export CSV", optAll != null && optAll.Count > 0 ? Color.FromRgb(60, 60, 75) : OffBg, Colors.White);
			SetBtn(btnOptFolder, "Open folder", Color.FromRgb(60, 60, 75), Colors.White);
			SetBtn(btnOptUseAtm, "Use ATM", simSource.StartsWith("Optimizer") ? Color.FromRgb(106, 90, 205) : Color.FromRgb(60, 60, 75), Colors.White);
			SetBtn(btnOptRank, "Rank: " + OptRankNames[optRankMode], Color.FromRgb(45, 45, 60), Colors.White);
			SetBtn(btnOptHide, optHideTestLoss ? "Hide test losers: ON" : "Hide test losers: OFF", optHideTestLoss ? Color.FromRgb(20, 140, 160) : OffBg, Colors.White);
			txtOptInfo.Text = optInfo + (string.IsNullOrEmpty(optRankInfo) ? "" : "\n" + optRankInfo);

			if (shownOptVersion == optVersion)
				return;
			shownOptVersion = optVersion;
			optList.Children.Clear();

			OptResult cur;
			List<OptResult> top;
			string curTitle;
			lock (optLock)
			{
				cur = optCurrent;
				top = optTop;
				curTitle = OptCurrentTitle();
			}
			if (cur != null)
				optList.Children.Add(OptCard(curTitle, cur, 0, true));
			if (top == null)
				return;
			for (int k = 0; k < top.Count; k++)
				optList.Children.Add(OptCard("#" + (k + 1) + "   " + OptLabel(top[k]), top[k], k + 1, false));
		}

		/// <summary>Title of the card for the chart test's own SL / TP: its rank, or why it is not ranked.</summary>
		private string OptCurrentTitle()
		{
			OptResult c = optCurrent;
			if (c == null)
				return "";
			string head = "Yours  " + OptLabel(c);
			if (optRanked == null)
				return head;
			int idx = optRanked.FindIndex(x => x.Stop == c.Stop && x.Target == c.Target && x.DayProfit == c.DayProfit && x.DayLoss == c.DayLoss);
			if (idx >= 0)
				return head + "  =  #" + (idx + 1) + " of " + optRanked.Count;
			if (c.Train.Trades < optMinTradesUsed) return head + "  (not ranked: < " + optMinTradesUsed + " train trades)";
			if (c.Train.Net <= 0) return head + "  (not ranked: train part lost)";
			if (optHideTestLoss && optHasTest && c.Test.Net <= 0) return head + "  (not ranked: test part lost)";
			return head + "  (outside the grid)";
		}

		/// <summary>"SL 120t  TP 500t" for a stop / target run, "Day +$450 / -$600" for a daily-limit run.</summary>
		private string OptLabel(OptResult r)
		{
			if (optRunKind == 1)
				return "Day " + (r.DayProfit > 0 ? "+" + Money(r.DayProfit) : "+off") + " / " + (r.DayLoss > 0 ? "-" + Money(r.DayLoss) : "-off");
			return "SL " + r.Stop + "t  TP " + r.Target + "t";
		}

		private static double OptKey(OptResult r, int mode, bool hasTest)
		{
			switch (mode)
			{
				case 4:
					double dd = Math.Max(r.Train.MaxDD, r.Test.MaxDD);
					return (r.Train.Net + r.Test.Net) / Math.Max(1.0, dd);
				case 1: return r.Train.Net + r.Test.Net;
				case 2: return r.Train.PF;
				case 3: return hasTest ? r.Test.Net : r.Train.Net;
				default: return hasTest ? Math.Min(r.Train.PF, r.Test.PF) : r.Train.PF;
			}
		}

		/// <summary>Ranks the last run's combinations with the current ranking and filter. No need to run again.</summary>
		private void RankOptimizer()
		{
			lock (optLock)
			{
				List<OptResult> all = optAll;
				if (all == null)
					return;
				int mode = optRankMode;
				bool hasTest = optHasTest;
				bool hide = optHideTestLoss && hasTest;
				int minTrades = optMinTradesUsed;

				optRanked = all.Where(x => x.Train.Trades >= minTrades && x.Train.Net > 0 && (!hide || x.Test.Net > 0))
					.OrderByDescending(x => OptKey(x, mode, hasTest))
					.ThenByDescending(x => x.Train.Net + x.Test.Net)
					.ToList();
				optTop = optRanked.Take(5).ToList();
				optRankInfo = "Ranked by " + OptRankNames[mode].ToLower() + ": " + optRanked.Count + " of " + all.Count + " combinations qualify"
					+ (optRanked.Count == 0 ? " - lower 'Min trades', turn off 'Hide test losers' or widen the grid." : ".");
			}
			optVersion++;
		}

		private Border OptCard(string titleText, OptResult r, int rank, bool isCurrent)
		{
			StackPanel st = new StackPanel();

			Grid head = new Grid();
			head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			TextBlock title = new TextBlock { Text = titleText, FontSize = (isCurrent ? 11 : 12) * ui, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
				Foreground = isCurrent ? Frozen(Color.FromRgb(255, 200, 100)) : Brushes.White, VerticalAlignment = VerticalAlignment.Center };
			head.Children.Add(title);
			if (!isCurrent)
			{
				OptResult chosen = r;
				Border use = MakeBtn("Use", delegate { UseOptResult(chosen, rank); });
				use.Padding = new Thickness(8 * ui, 2 * ui, 8 * ui, 2 * ui);
				SetBtn(use, "Use", Color.FromRgb(20, 140, 160), Colors.White);
				Grid.SetColumn(use, 1);
				head.Children.Add(use);
			}
			st.Children.Add(head);

			st.Children.Add(OptLine("Train", r.Train, Color.FromRgb(210, 210, 210)));
			if (optRunKind == 1)
				st.Children.Add(OptDaysLine(r.Train, Color.FromRgb(160, 160, 160)));
			if (optHasTest)
			{
				Color tc = r.Test.Trades == 0 ? Color.FromRgb(150, 150, 150)
					: (r.Test.Net > 0 && r.Test.PF >= 1.0 ? Color.FromRgb(50, 205, 50) : Color.FromRgb(240, 70, 70));
				st.Children.Add(OptLine("Test ", r.Test, tc));
				if (optRunKind == 1)
					st.Children.Add(OptDaysLine(r.Test, Color.FromRgb(160, 160, 160)));
			}

			return new Border { Child = st, Background = Frozen(isCurrent ? Color.FromRgb(45, 38, 25) : Color.FromRgb(34, 34, 40)),
				BorderBrush = Frozen(isCurrent ? Color.FromRgb(140, 110, 50) : Color.FromRgb(70, 70, 85)), BorderThickness = new Thickness(1),
				CornerRadius = new CornerRadius(3), Padding = new Thickness(5 * ui, 3 * ui, 5 * ui, 3 * ui), Margin = new Thickness(0, 2 * ui, 0, 2 * ui) };
		}

		private TextBlock OptDaysLine(TestRow t, Color fg)
		{
			string text = "      stopped: " + t.ProfitDays + " target / " + t.LossDays + " loss of " + t.Days + " days";
			return new TextBlock { Text = text, FontSize = 10 * ui, FontFamily = new FontFamily("Consolas"), Foreground = Frozen(fg) };
		}

		private TextBlock OptLine(string label, TestRow t, Color fg)
		{
			string win = t.Trades > 0 ? (100.0 * t.Wins / t.Trades).ToString("0", CultureInfo.InvariantCulture) + "%" : "-";
			string text = label + " " + t.Trades + "tr  " + win + "  PF " + ProfitFactor(t) + "\n      " + Money(t.Net) + "   DD -" + Money(t.MaxDD).TrimStart('-');
			return new TextBlock { Text = text, FontSize = 10.5 * ui, FontFamily = new FontFamily("Consolas"), Foreground = Frozen(fg), Margin = new Thickness(0, 1 * ui, 0, 0) };
		}

		/// <summary>Runs the stop x target grid on a background thread, on a snapshot of the bars.</summary>
		private void StartOptimizer()
		{
			if (optRunning)
				return;

			List<BarRec> snap;
			lock (recsLock)
				snap = new List<BarRec>(recs);
			int n = snap.Count;
			int start = TestBars > 0 ? Math.Max(1, n - TestBars) : 1;
			if (n - start < 50)
			{
				optInfo = "Not enough bars on the chart.";
				return;
			}

			int trainPct = Math.Max(10, Math.Min(100, OptTrainPercent));
			int split = trainPct >= 100 ? n : start + (int)((n - start) * trainPct / 100.0);
			int mask = TestMasks[optRow];
			string rowName = TestNames[optRow];
			bool useEma = emaOn, useMacd = macdOn, useTime = timeOn, rev = reverseOn;
			int conf = confCount, trail = trailMode;
			double qty = simQty > 0 ? simQty : TestQuantity;

			double curStop = simStopTicks > 0 ? simStopTicks : TestStopTicks;
			double curTarget = simTargetTicks > 0 ? simTargetTicks : TestTargetTicks;
			double curProfit = MaxProfit, curLoss = MaxLoss;
			int kind = optKind;

			// Stop / target search: the grid of 11. Optimizer with today's daily limits.
			// Daily-limit search: the chart test's SL / TP with every daily profit x daily loss of the grid (0 = off).
			List<double> stops, targets, profits, losses;
			if (kind == 1)
			{
				stops = new List<double> { curStop };
				targets = new List<double> { curTarget };
				profits = Range(0, OptDayProfitMax, OptDayProfitStep).Select(v => (double)v).ToList();
				losses = Range(0, OptDayLossMax, OptDayLossStep).Select(v => (double)v).ToList();
			}
			else
			{
				stops = Range(OptStopMin, OptStopMax, OptStopStep).Select(v => (double)v).ToList();
				targets = Range(OptTargetMin, OptTargetMax, OptTargetStep).Select(v => (double)v).ToList();
				profits = new List<double> { curProfit };
				losses = new List<double> { curLoss };
			}
			int combos = stops.Count * targets.Count * profits.Count * losses.Count;
			if (combos > 20000)
			{
				optInfo = "Grid too big (" + combos + " combinations) - raise the steps.";
				return;
			}

			DateTime from = snap[Math.Min(start, n - 1)] != null ? snap[Math.Min(start, n - 1)].Time : DateTime.MinValue;
			DateTime cut = split < n && snap[split] != null ? snap[split].Time : DateTime.MaxValue;
			optRunDesc = rowName + " | EMA " + (useEma ? "on" : "off") + " | MACD " + (useMacd ? "on" : "off") + " | TIME " + (useTime ? StartTime + "-" + EndTime : "off")
				+ " | Conf " + conf + " | Reverse " + (rev ? "on" : "off") + " | Trail " + TrailLabel(trail) + " | Qty " + qty
				+ " | Daily profit " + (MaxProfit > 0 ? MaxProfit.ToString("0", CultureInfo.InvariantCulture) : "off") + " | Daily loss " + (MaxLoss > 0 ? MaxLoss.ToString("0", CultureInfo.InvariantCulture) : "off");
			if (kind == 1)
				optRunDesc += " | Searched daily limits with SL " + curStop + " / TP " + curTarget;

			optRunning = true;
			optInfo = "Running " + combos + " combinations on " + rowName + "...";
			int minTrades = OptMinTrades;

			System.Threading.Tasks.Task.Factory.StartNew(delegate
			{
				DateTime t0 = DateTime.Now;
				try
				{
					List<OptResult> all = new List<OptResult>();
					foreach (double sTicks in stops)
						foreach (double tTicks in targets)
							foreach (double dp in profits)
								foreach (double dl in losses)
								{
									OptResult r = new OptResult { Stop = sTicks, Target = tTicks, DayProfit = dp, DayLoss = dl };
									r.Train = Simulate(snap, start, split, mask, useEma, useMacd, useTime, conf, trail, rev, sTicks, tTicks, qty, dp, dl);
									r.Test = split < n ? Simulate(snap, split, n, mask, useEma, useMacd, useTime, conf, trail, rev, sTicks, tTicks, qty, dp, dl) : new TestRow();
									all.Add(r);
								}

					OptResult cur = all.FirstOrDefault(x => x.Stop == curStop && x.Target == curTarget && x.DayProfit == curProfit && x.DayLoss == curLoss);
					if (cur == null)
					{
						cur = new OptResult { Stop = curStop, Target = curTarget, DayProfit = curProfit, DayLoss = curLoss };
						cur.Train = Simulate(snap, start, split, mask, useEma, useMacd, useTime, conf, trail, rev, curStop, curTarget, qty, curProfit, curLoss);
						cur.Test = split < n ? Simulate(snap, split, n, mask, useEma, useMacd, useTime, conf, trail, rev, curStop, curTarget, qty, curProfit, curLoss) : new TestRow();
					}

					lock (optLock)
					{
						optRunKind = kind;
						optAll = all;
						optCurrent = cur;
						optHasTest = split < n;
						optMinTradesUsed = minTrades;
					}
					RankOptimizer();

					string period = from.ToString("dd.MM HH:mm") + (split < n ? "  |  test from " + cut.ToString("dd.MM HH:mm") : "  |  no test part");
					optInfo = all.Count + " combinations in " + (int)(DateTime.Now - t0).TotalMilliseconds + " ms  -  " + rowName
						+ "\nTrain " + trainPct + "% from " + period;
				}
				catch (Exception ex)
				{
					optInfo = "Optimizer error: " + ex.Message;
				}
				finally
				{
					optRunning = false;
					optVersion++;
				}
			});
		}

		private static List<int> Range(int from, int to, int step)
		{
			List<int> list = new List<int>();
			step = Math.Max(1, step);
			for (int v = Math.Min(from, to); v <= Math.Max(from, to); v += step)
				list.Add(v);
			return list;
		}

		private void UseOptResult(OptResult r, int rank)
		{
			if (optRunKind == 1)
			{
				MaxProfit = r.DayProfit;
				MaxLoss = r.DayLoss;
				StepLimit(true, 0);		// re-checks a halt, sets the status line and re-runs the chart test
				SetStatus("Daily limits from optimizer #" + rank + ": profit " + (MaxProfit > 0 ? Money(MaxProfit) : "off") + " / loss " + (MaxLoss > 0 ? Money(MaxLoss) : "off") + " - live too");
				return;
			}
			simStopTicks	= r.Stop;
			simTargetTicks	= r.Target;
			if (simQty <= 0) simQty = TestQuantity;
			simSource		= "Optimizer #" + rank;
			SetStatus("Chart test now uses optimizer #" + rank + ": SL " + r.Stop + "t / TP " + r.Target + "t (your ATM is unchanged)");
			OnUiChanged(true);
		}

		private void UseAtmForTest()
		{
			if (atmSelector != null && atmSelector.SelectedAtmStrategy != null)
				LoadSimParamsFromAtm(atmSelector.SelectedAtmStrategy);
			else
				LoadSimParamsFromTemplateFile(liveTemplate);
			SetStatus("Chart test back on the ATM template values");
			OnUiChanged(true);
		}

		#region Trades of one ATM

		private int trRow = 2;						// index into TestMasks / TestNames - default BUY+SELL
		private string trAtm = "";					// "" = the chart test's SL / TP
		private List<SimTrade> trList;
		private string trInfo = "Pick an ATM and a signal row, then press SHOW TRADES.";
		private string trDesc = "";
		private int trVersion, shownTrVersion = -1;
		private Border btnTrAtm, btnTrRow, btnTrRun, btnTrExport;
		private TextBlock txtTrInfo;
		private Grid trGrid;
		private const int TrShown = 60;				// newest trades listed in the panel (the CSV has all)

		private void BuildTradesSection(StackPanel sec)
		{
			btnTrAtm = MakeBtn("", delegate
			{
				List<string> names = new List<string> { "" };
				names.AddRange(PAAFAtmTemplateConverter.ListTemplates());
				int k = names.IndexOf(trAtm);
				trAtm = names[(k + 1) % names.Count];
				RunTrades();
			});
			sec.Children.Add(btnTrAtm);

			btnTrRow = MakeBtn("", delegate { trRow = (trRow + 1) % TestMasks.Length; RunTrades(); });
			sec.Children.Add(btnTrRow);

			Grid g = Columns(3);
			btnTrRun	= MakeBtn("SHOW TRADES", delegate { RunTrades(); });
			btnTrExport	= MakeBtn("Export CSV", delegate { ExportTrades(); });
			Border btnFolder = MakeBtn("Open folder", delegate { OpenExportFolder(); });
			SetBtn(btnFolder, "Open folder", Color.FromRgb(60, 60, 75), Colors.White);
			Grid.SetColumn(btnTrRun, 0); Grid.SetColumn(btnTrExport, 1); Grid.SetColumn(btnFolder, 2);
			g.Children.Add(btnTrRun); g.Children.Add(btnTrExport); g.Children.Add(btnFolder);
			sec.Children.Add(g);

			txtTrInfo = InfoLine("");
			sec.Children.Add(txtTrInfo);

			trGrid = new Grid { Margin = new Thickness(0, 3 * ui, 0, 0) };
			foreach (double w in new double[] { 1.6, 1.1, 1.1, 1.1, 1.2 })
				trGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
			sec.Children.Add(trGrid);

			TextBlock note = InfoLine("Same simulation as the chart test (your filters, confirmation, trail, reverse and daily limits), "
				+ "with the stop / target / quantity of the ATM picked here. Newest first; Export CSV writes every trade. The optimizer is not changed.");
			note.FontStyle = FontStyles.Italic;
			note.Foreground = Frozen(Color.FromRgb(130, 130, 130));
			sec.Children.Add(note);
		}

		private void RefreshTrades()
		{
			if (btnTrAtm == null)
				return;
			SetBtn(btnTrAtm, "ATM: " + (trAtm == "" ? "chart test SL / TP" : trAtm) + "   (click to change)", Color.FromRgb(45, 45, 60), Colors.White);
			SetBtn(btnTrRow, "Signals: " + TestNames[trRow] + "   (click to change)", Color.FromRgb(45, 45, 60), Colors.White);
			SetBtn(btnTrRun, "SHOW TRADES", Color.FromRgb(20, 140, 160), Colors.White);
			SetBtn(btnTrExport, "Export CSV", trList != null && trList.Count > 0 ? Color.FromRgb(60, 60, 75) : OffBg, Colors.White);
			txtTrInfo.Text = trInfo;

			if (shownTrVersion == trVersion)
				return;
			shownTrVersion = trVersion;
			trGrid.Children.Clear();
			trGrid.RowDefinitions.Clear();
			List<SimTrade> list = trList;
			if (list == null || list.Count == 0)
				return;

			TrRow(0, new[] { "Entry", "Side", "Exit", "P&L", "Total" }, Color.FromRgb(150, 150, 150), true);
			double[] totals = new double[list.Count];
			double run = 0;
			for (int k = 0; k < list.Count; k++) { run += list[k].Pnl; totals[k] = run; }
			int row = 1;
			for (int k = list.Count - 1; k >= 0 && row <= TrShown; k--, row++)
			{
				SimTrade t = list[k];
				string side = (t.Long ? "L " : "S ") + ShortSig(t.Type);
				Color fg = t.Pnl >= 0 ? Color.FromRgb(120, 220, 120) : Color.FromRgb(240, 90, 90);
				TrRow(row, new[] { t.EntryTime.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture), side, t.Reason, Money(t.Pnl), Money(totals[k]) }, fg, false);
			}
		}

		private static string ShortSig(int type)
		{
			switch (type)
			{
				case SIG_BUY: return "BUY";
				case SIG_SELL: return "SELL";
				case SIG_CLONG: return "C-L";
				case SIG_CSHORT: return "C-S";
				default: return "?";
			}
		}

		private void TrRow(int row, string[] cells, Color fg, bool bold)
		{
			trGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			for (int c = 0; c < cells.Length; c++)
			{
				TextBlock tb = new TextBlock { Text = cells[c], FontSize = 10.5 * ui, FontFamily = new FontFamily("Consolas"),
					FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, Foreground = Frozen(fg),
					HorizontalAlignment = c < 3 ? HorizontalAlignment.Left : HorizontalAlignment.Right, Margin = new Thickness(0, 1 * ui, 0, 1 * ui) };
				Grid.SetRow(tb, row);
				Grid.SetColumn(tb, c);
				trGrid.Children.Add(tb);
			}
		}

		/// <summary>Simulates every loaded candle with the picked ATM and signal row and keeps each trade.</summary>
		private void RunTrades()
		{
			double stopT, tgtT, qty;
			string from;
			if (trAtm == "")
			{
				stopT	= simStopTicks > 0 ? simStopTicks : TestStopTicks;
				tgtT	= simTargetTicks > 0 ? simTargetTicks : TestTargetTicks;
				qty		= simQty > 0 ? simQty : TestQuantity;
				from	= "chart test";
			}
			else if (!ReadAtmTemplate(trAtm, out stopT, out tgtT, out qty))
			{
				trList = null;
				trInfo = "ATM '" + trAtm + "' could not be read (missing, or its stop / target is not in ticks).";
				trVersion++;
				return;
			}
			else
				from = trAtm;

			List<BarRec> snap;
			lock (recsLock)
				snap = new List<BarRec>(recs);
			int n = snap.Count;
			int start = TestBars > 0 ? Math.Max(1, n - TestBars) : 1;
			if (n - start < 10)
			{
				trList = null;
				trInfo = "Not enough bars on the chart.";
				trVersion++;
				return;
			}

			bool useEma = emaOn, useMacd = macdOn, useTime = timeOn, rev = reverseOn;
			int conf = confCount, trail = trailMode;
			List<SimTrade> log = new List<SimTrade>();
			TestRow r = Simulate(snap, start, n, TestMasks[trRow], useEma, useMacd, useTime, conf, trail, rev, stopT, tgtT, qty, MaxProfit, MaxLoss, log);

			int streak = 0, worst = 0;
			foreach (SimTrade t in log)
			{
				streak = t.Pnl < 0 ? streak + 1 : 0;
				worst = Math.Max(worst, streak);
			}
			CultureInfo ci = CultureInfo.InvariantCulture;
			string reasons = string.Join("  ", log.GroupBy(t => t.Reason).OrderByDescending(x => x.Count()).Select(x => x.Key + " " + x.Count()));
			trDesc = TestNames[trRow] + " | ATM " + from + " | SL " + stopT.ToString(ci) + "t TP " + (tgtT > 0 ? tgtT.ToString(ci) + "t" : "none") + " x" + qty.ToString(ci)
				+ " | EMA " + (useEma ? "on" : "off") + " | MACD " + (useMacd ? "on" : "off") + " | TIME " + (useTime ? StartTime + "-" + EndTime : "off")
				+ " | Conf " + conf + " | Reverse " + (rev ? "on" : "off") + " | Trail " + TrailLabel(trail)
				+ " | Daily profit " + (MaxProfit > 0 ? MaxProfit.ToString("0", ci) : "off") + " | Daily loss " + (MaxLoss > 0 ? MaxLoss.ToString("0", ci) : "off");
			trList = log;
			trInfo = "SL " + stopT + "t   TP " + (tgtT > 0 ? tgtT + "t" : "none") + "   x" + qty + "   (" + from + ")"
				+ "\n" + r.Trades + " trades   " + WinPct(r) + "% win   " + Money(r.Net) + "   PF " + r.PF.ToString("0.00", ci)
				+ "\nMax drawdown " + Money(-r.MaxDD) + "   longest losing streak " + worst + "   over " + r.Days + " sessions"
				+ (log.Count > 0 ? "\nExits: " + reasons : "")
				+ (log.Count > TrShown ? "\nShowing the newest " + TrShown + " - Export CSV has all " + log.Count + "." : "");
			trVersion++;
		}

		private void ExportTrades()
		{
			List<SimTrade> list = trList;
			if (list == null || list.Count == 0)
			{
				SetStatus("Press SHOW TRADES first, then export");
				return;
			}
			try
			{
				string dir = ExportFolder();
				Directory.CreateDirectory(dir);
				string inst = Instrument.FullName.Replace(" ", "_").Replace("/", "-");
				string atm = (trAtm == "" ? "charttest" : trAtm);
				foreach (char c in Path.GetInvalidFileNameChars())
					atm = atm.Replace(c, '_');
				string file = Path.Combine(dir, "PAAF_trades_" + inst + "_" + TestNames[trRow].Replace("C-L+C-S", "CLONG_CSHORT").Replace("+", "")
					+ "_" + atm.Replace(" ", "_") + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");

				CultureInfo ci = CultureInfo.InvariantCulture;
				System.Text.StringBuilder sb = new System.Text.StringBuilder();
				sb.AppendLine("# PAAF trades;" + Instrument.FullName + ";" + BarsPeriod + ";" + trDesc.Replace(";", ","));
				sb.AppendLine("n;entry_time;exit_time;side;pattern;entry;exit;reason;ticks;pnl;total;candles");
				double total = 0;
				double tick = TickSize;
				for (int k = 0; k < list.Count; k++)
				{
					SimTrade t = list[k];
					total += t.Pnl;
					double ticks = tick > 0 ? Math.Round((t.Exit - t.Entry) * (t.Long ? 1 : -1) / tick) : 0;
					sb.AppendLine(string.Join(";", new string[] {
						(k + 1).ToString(ci),
						t.EntryTime.ToString("yyyy-MM-dd HH:mm:ss", ci), t.ExitTime.ToString("yyyy-MM-dd HH:mm:ss", ci),
						t.Long ? "Long" : "Short", SigName[t.Type],
						t.Entry.ToString(ci), t.Exit.ToString(ci), t.Reason, ticks.ToString("0", ci),
						t.Pnl.ToString("0.00", ci), total.ToString("0.00", ci), t.Bars.ToString(ci) }));
				}
				File.WriteAllText(file, sb.ToString());
				SetStatus("Exported " + list.Count + " trades to " + file);
			}
			catch (Exception ex)
			{
				SetStatus("Export failed: " + ex.Message);
			}
		}

		#endregion

		private string ExportFolder()
		{
			return Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "PAAF");
		}

		private void ExportOptimizer()
		{
			List<OptResult> all = optAll;
			if (all == null || all.Count == 0)
			{
				SetStatus("Run the optimizer first, then export");
				return;
			}
			try
			{
				string dir = ExportFolder();
				Directory.CreateDirectory(dir);
				string inst = Instrument.FullName.Replace(" ", "_").Replace("/", "-");
				string file = Path.Combine(dir, "PAAF_optimizer_" + inst + "_" + TestNames[optRow].Replace("C-L+C-S", "CLONG_CSHORT").Replace("+", "") + (optRunKind == 1 ? "_DAILY" : "") + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");

				CultureInfo ci = CultureInfo.InvariantCulture;
				System.Text.StringBuilder sb = new System.Text.StringBuilder();
				sb.AppendLine("# PAAF optimizer;" + Instrument.FullName + ";" + BarsPeriod + ";" + optRunDesc.Replace(";", ","));
				sb.AppendLine("rank;stop_ticks;target_ticks;train_trades;train_win_pct;train_net;train_pf;train_max_dd;test_trades;test_win_pct;test_net;test_pf;test_max_dd;"
					+ "daily_profit;daily_loss;train_days;train_days_target;train_days_loss;test_days;test_days_target;test_days_loss");

				List<OptResult> ranked;
				lock (optLock)
					ranked = optRanked != null ? new List<OptResult>(optRanked) : new List<OptResult>();
				sb.Insert(0, "# ranking;" + OptRankNames[optRankMode] + (optHideTestLoss ? " (test losers hidden)" : "") + "\n");
				List<OptResult> ordered = ranked.Concat(all.Where(x => !ranked.Contains(x)).OrderByDescending(x => x.Train.Net + x.Test.Net)).ToList();
				foreach (OptResult r in ordered)
				{
					int rank = ranked.IndexOf(r) + 1;
					sb.AppendLine(string.Join(";", new string[] {
						rank > 0 ? rank.ToString(ci) : "",
						r.Stop.ToString(ci), r.Target.ToString(ci),
						r.Train.Trades.ToString(ci), WinPct(r.Train), r.Train.Net.ToString("0.00", ci), r.Train.PF.ToString("0.00", ci), r.Train.MaxDD.ToString("0.00", ci),
						r.Test.Trades.ToString(ci), WinPct(r.Test), r.Test.Net.ToString("0.00", ci), r.Test.PF.ToString("0.00", ci), r.Test.MaxDD.ToString("0.00", ci),
						r.DayProfit.ToString("0", ci), r.DayLoss.ToString("0", ci),
						r.Train.Days.ToString(ci), r.Train.ProfitDays.ToString(ci), r.Train.LossDays.ToString(ci),
						r.Test.Days.ToString(ci), r.Test.ProfitDays.ToString(ci), r.Test.LossDays.ToString(ci) }));
				}
				File.WriteAllText(file, sb.ToString());
				optLastFile = file;
				SetStatus("Exported " + all.Count + " rows to " + file);
			}
			catch (Exception ex)
			{
				SetStatus("Export failed: " + ex.Message);
			}
		}

		private static string WinPct(TestRow t)
		{
			return t.Trades > 0 ? (100.0 * t.Wins / t.Trades).ToString("0.0", CultureInfo.InvariantCulture) : "";
		}

		private void OpenExportFolder()
		{
			try
			{
				string dir = ExportFolder();
				Directory.CreateDirectory(dir);
				if (!string.IsNullOrEmpty(optLastFile) && File.Exists(optLastFile))
					System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + optLastFile + "\"");
				else
					System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
			}
			catch (Exception ex)
			{
				SetStatus("Could not open folder: " + ex.Message);
			}
		}

		#endregion

		#region Properties

		[TypeConverter(typeof(PAAFAtmTemplateConverter))]
		[Display(Name = "ATM template", Order = 1, GroupName = "01. Execution", Description = "ATM template used for every entry. Can also be changed from the panel's list while running.")]
		public string AtmTemplate { get; set; }

		[Range(1, 100)]
		[Display(Name = "Doji % (continuation)", Order = 1, GroupName = "02. Signals", Description = "A continuation candle is a Heiken Ashi candle whose body is no more than this % of its range.")]
		public int DojiPercent { get; set; }

		[Range(0, 3)]
		[Display(Name = "Confirmation candles at start", Order = 2, GroupName = "02. Signals", Description = "0-3. Can be changed from the panel.")]
		public int DefaultConfirmationCandles { get; set; }

		[Display(Name = "Reverse on opposite signal at start", Order = 9, GroupName = "02. Signals", Description = "On: an opposite signal closes the open trade and takes the new one. Off: it is skipped. Can be changed from the panel.")]
		public bool ReverseOnAtStart { get; set; }

		[Display(Name = "Show signal labels", Order = 3, GroupName = "02. Signals")]
		public bool ShowSignalLabels { get; set; }

		[Display(Name = "Show filtered signals (faded)", Order = 4, GroupName = "02. Signals", Description = "Signals blocked by the EMA / MACD / time filter are drawn faded so you can see why no trade was taken.")]
		public bool ShowFilteredSignals { get; set; }

		[XmlIgnore]
		[Display(Name = "Buy Long color", Order = 5, GroupName = "02. Signals")]
		public Brush BuyColor { get; set; }
		[Browsable(false)]
		public string BuyColorSerialize { get { return Serialize.BrushToString(BuyColor); } set { BuyColor = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Sell Short color", Order = 6, GroupName = "02. Signals")]
		public Brush SellColor { get; set; }
		[Browsable(false)]
		public string SellColorSerialize { get { return Serialize.BrushToString(SellColor); } set { SellColor = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Continue Long color", Order = 7, GroupName = "02. Signals")]
		public Brush ContLongColor { get; set; }
		[Browsable(false)]
		public string ContLongColorSerialize { get { return Serialize.BrushToString(ContLongColor); } set { ContLongColor = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Continue Short color", Order = 8, GroupName = "02. Signals")]
		public Brush ContShortColor { get; set; }
		[Browsable(false)]
		public string ContShortColorSerialize { get { return Serialize.BrushToString(ContShortColor); } set { ContShortColor = Serialize.StringToBrush(value); } }

		[Display(Name = "Use Heiken Ashi", Order = 1, GroupName = "03. SMM match", Description = "Same as 'Use Heiken Ashi Chart' in SMM - Main.")]
		public bool UseHeikenAshi { get; set; }

		[Display(Name = "Candle colour (trend)", Order = 2, GroupName = "03. SMM match", Description = "Same as 'Match Candle Colors To' in SMM - Main. CandleBody = candle coloring matching disabled.")]
		public PAAFCandleColoring CandleColoring { get; set; }

		[Display(Name = "EMA filter on at start", Order = 1, GroupName = "04. Filters")]
		public bool EmaFilterOnAtStart { get; set; }

		[Range(1, 1000)]
		[Display(Name = "EMA period", Order = 2, GroupName = "04. Filters", Description = "Long only when the candle closes above this EMA, short only below.")]
		public int EmaPeriod { get; set; }

		[Display(Name = "MACD filter on at start", Order = 3, GroupName = "04. Filters")]
		public bool MacdFilterOnAtStart { get; set; }

		[Range(1, 200)]
		[Display(Name = "MACD fast", Order = 4, GroupName = "04. Filters")]
		public int MacdFast { get; set; }

		[Range(1, 200)]
		[Display(Name = "MACD slow", Order = 5, GroupName = "04. Filters")]
		public int MacdSlow { get; set; }

		[Range(1, 200)]
		[Display(Name = "MACD smooth", Order = 6, GroupName = "04. Filters")]
		public int MacdSmooth { get; set; }

		[Range(2, 5000)]
		[Display(Name = "MACD 0-100 lookback (N)", Order = 7, GroupName = "04. Filters", Description = "The MACD Avg line is rescaled between its highest (100) and lowest (0) value of the last N candles.")]
		public int MacdLookback { get; set; }

		[Range(0, 100)]
		[Display(Name = "MACD short level (>=)", Order = 8, GroupName = "04. Filters")]
		public double MacdHighLevel { get; set; }

		[Range(0, 100)]
		[Display(Name = "MACD long level (<=)", Order = 9, GroupName = "04. Filters")]
		public double MacdLowLevel { get; set; }

		[Display(Name = "Trail at start", Order = 1, GroupName = "05. Trail", Description = "Can be changed from the panel. Candles: stop follows the lowest low (long) / highest high (short) of the last 1-4 candles. Bollinger: follows the middle band.")]
		public PAAFTrailMode TrailAtStart { get; set; }

		[Range(-100, 1000)]
		[Display(Name = "Candle trail buffer (ticks)", Order = 2, GroupName = "05. Trail")]
		public int CandleTrailBufferTicks { get; set; }

		[Range(2, 500)]
		[Display(Name = "Bollinger period", Order = 3, GroupName = "05. Trail", Description = "Period of the Bollinger middle band (SMA). Match your Bollinger indicator (15).")]
		public int BollingerPeriod { get; set; }

		[Range(-100, 1000)]
		[Display(Name = "Bollinger trail buffer (ticks)", Order = 4, GroupName = "05. Trail")]
		public int BollingerTrailBufferTicks { get; set; }

		[Display(Name = "Time filter on at start", Order = 1, GroupName = "06. Time window")]
		public bool TimeFilterOnAtStart { get; set; }

		[Display(Name = "Start time (HH:mm)", Order = 2, GroupName = "06. Time window")]
		public string StartTime { get; set; }

		[Display(Name = "End time (HH:mm)", Order = 3, GroupName = "06. Time window")]
		public string EndTime { get; set; }

		[Range(0, double.MaxValue)]
		[Display(Name = "Max profit $ (0 = off)", Order = 1, GroupName = "07. Daily profit / loss", Description = "Daily profit target. Live: account realized + open PnL for the session; when reached, flatten this instrument and stop trading until the next session. Chart test / optimizer: stop taking trades for the day once the closed trades reach it. Adjustable from the panel.")]
		public double MaxProfit { get; set; }

		[Range(0, double.MaxValue)]
		[Display(Name = "Max loss $ (0 = off)", Order = 2, GroupName = "07. Daily profit / loss", Description = "Daily loss limit, as a positive number. Same rules as the profit target. Adjustable from the panel.")]
		public double MaxLoss { get; set; }

		[Range(0, int.MaxValue)]
		[Display(Name = "Test last N candles (0 = all)", Order = 1, GroupName = "08. Chart test")]
		public int TestBars { get; set; }

		[Range(1, 100000)]
		[Display(Name = "Fallback stop (ticks)", Order = 2, GroupName = "08. Chart test", Description = "Used only when the ATM template's stop cannot be read.")]
		public int TestStopTicks { get; set; }

		[Range(0, 100000)]
		[Display(Name = "Fallback target (ticks, 0 = none)", Order = 3, GroupName = "08. Chart test")]
		public int TestTargetTicks { get; set; }

		[Range(1, 1000)]
		[Display(Name = "Fallback quantity", Order = 4, GroupName = "08. Chart test")]
		public int TestQuantity { get; set; }

		[Display(Name = "Show position labels", Order = 1, GroupName = "09. Position labels", Description = "Entry / stop / target labels with ticks and $ for the open position.")]
		public bool ShowPositionLabels { get; set; }

		[Range(0, 2000)]
		[Display(Name = "Gap from right edge (px)", Order = 2, GroupName = "09. Position labels", Description = "Raise it if the labels overlap NinjaTrader's own order labels.")]
		public int PositionLabelGap { get; set; }

		[Range(0.6, 2.0)]
		[Display(Name = "Panel scale", Order = 1, GroupName = "10. Panel")]
		public double PanelScale { get; set; }

		[Range(220, 600)]
		[Display(Name = "Panel width (px)", Order = 2, GroupName = "10. Panel", Description = "Width of the panel at scale 1.0 (default 300).")]
		public int PanelWidth { get; set; }

		[Range(1, 100000)]
		[Display(Name = "Stop from (ticks)", Order = 1, GroupName = "11. Optimizer")]
		public int OptStopMin { get; set; }

		[Range(1, 100000)]
		[Display(Name = "Stop to (ticks)", Order = 2, GroupName = "11. Optimizer")]
		public int OptStopMax { get; set; }

		[Range(1, 10000)]
		[Display(Name = "Stop step (ticks)", Order = 3, GroupName = "11. Optimizer")]
		public int OptStopStep { get; set; }

		[Range(1, 100000)]
		[Display(Name = "Target from (ticks)", Order = 4, GroupName = "11. Optimizer")]
		public int OptTargetMin { get; set; }

		[Range(1, 100000)]
		[Display(Name = "Target to (ticks)", Order = 5, GroupName = "11. Optimizer")]
		public int OptTargetMax { get; set; }

		[Range(1, 10000)]
		[Display(Name = "Target step (ticks)", Order = 6, GroupName = "11. Optimizer")]
		public int OptTargetStep { get; set; }

		[Range(1, 100000)]
		[Display(Name = "Min trades (train part)", Order = 7, GroupName = "11. Optimizer", Description = "Combinations with fewer trades in the train part are not ranked - they are usually luck.")]
		public int OptMinTrades { get; set; }

		[Range(10, 100)]
		[Display(Name = "Train part (% of bars)", Order = 8, GroupName = "11. Optimizer", Description = "The best stop / target are picked on the first X% of the bars, then checked on the rest (which the optimizer never saw). 100 = no check.")]
		public int OptTrainPercent { get; set; }

		[Range(50, 100000)]
		[Display(Name = "Daily profit search up to ($)", Order = 9, GroupName = "11. Optimizer", Description = "'Search: daily profit / loss' tries daily profit targets from 0 (off) up to this value.")]
		public int OptDayProfitMax { get; set; }

		[Range(10, 10000)]
		[Display(Name = "Daily profit step ($)", Order = 10, GroupName = "11. Optimizer")]
		public int OptDayProfitStep { get; set; }

		[Range(50, 100000)]
		[Display(Name = "Daily loss search up to ($)", Order = 11, GroupName = "11. Optimizer", Description = "'Search: daily profit / loss' tries daily loss limits from 0 (off) up to this value.")]
		public int OptDayLossMax { get; set; }

		[Range(10, 10000)]
		[Display(Name = "Daily loss step ($)", Order = 12, GroupName = "11. Optimizer")]
		public int OptDayLossStep { get; set; }

		#endregion

		#region Helpers

		private void SetStatus(string text)
		{
			statusText = DateTime.Now.ToString("HH:mm:ss") + "  " + text;
			Print(Name + " " + Instrument.FullName + ": " + text);
		}

		private string FormatPrice(double price)
		{
			return Instrument.MasterInstrument.FormatPrice(price);
		}

		private static string Money(double v)
		{
			return (v < 0 ? "-$" : "$") + Math.Abs(v).ToString("N2", CultureInfo.InvariantCulture);
		}

		/// <summary>Runs an action on the strategy's data thread (safe from the panel buttons).</summary>
		private void OnDataThread(Action action)
		{
			try
			{
				TriggerCustomEvent(o => action(), null);
			}
			catch (Exception ex)
			{
				Print(Name + " event error: " + ex.Message);
			}
		}

		#endregion
	}
}
