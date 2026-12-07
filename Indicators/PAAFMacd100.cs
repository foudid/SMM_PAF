//////////////////////////////////////////////////////////////////////////////////////////////////////
//  Indicator   : PAAFMacd100  ("PAAF MACD 0-100")
//  Description : The MACD Avg (signal) line rescaled to 0-100 over the last N bars, exactly as the
//                PAAF strategy's MACD filter sees it. 100 = highest Avg of the last N bars,
//                0 = lowest. Lines at the High / Low levels show the short / long zones.
//  History     : 07-Dec-2026  1.0  Initial version.
//////////////////////////////////////////////////////////////////////////////////////////////////////

#region Using declarations
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows.Media;
using System.Xml.Serialization;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
	public class PAAFMacd100 : Indicator
	{
		private MACD macd;

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description					= "MACD Avg line rescaled to 0-100 over the last N bars - what the PAAF MACD filter sees.";
				Name						= "PAAF MACD 0-100";
				Calculate					= Calculate.OnBarClose;
				IsOverlay					= false;
				DisplayInDataBox			= true;
				DrawOnPricePanel			= false;
				PaintPriceMarkers			= true;
				ScaleJustification			= ScaleJustification.Right;
				IsSuspendedWhileInactive	= true;

				Fast			= 10;
				Slow			= 14;
				Smooth			= 6;
				Lookback		= 50;
				HighLevel		= 90;
				LowLevel		= 10;
				ShortZoneColor	= Brushes.Red;
				LongZoneColor	= Brushes.Lime;

				AddPlot(new Stroke(Brushes.DodgerBlue, 2), PlotStyle.Line, "MACD 0-100");
				AddLine(new Stroke(Brushes.Red, DashStyleHelper.Dash, 1), 90, "High");
				AddLine(new Stroke(Brushes.DimGray, DashStyleHelper.Dot, 1), 50, "Mid");
				AddLine(new Stroke(Brushes.Lime, DashStyleHelper.Dash, 1), 10, "Low");
			}
			else if (State == State.Configure)
			{
				Lines[0].Value = HighLevel;
				Lines[2].Value = LowLevel;
			}
			else if (State == State.DataLoaded)
			{
				macd = MACD(Input, Fast, Slow, Smooth);
			}
		}

		protected override void OnBarUpdate()
		{
			double v = Normalize(macd.Avg, Lookback, CurrentBar);
			Value[0] = v;

			if (v >= HighLevel)
				PlotBrushes[0][0] = ShortZoneColor;
			else if (v <= LowLevel)
				PlotBrushes[0][0] = LongZoneColor;
		}

		/// <summary>Rescales series[0] to 0-100 against the highest / lowest of its last 'lookback' values.</summary>
		public static double Normalize(ISeries<double> series, int lookback, int currentBar)
		{
			int n = Math.Max(2, Math.Min(lookback, currentBar + 1));
			double hi = double.MinValue, lo = double.MaxValue;
			for (int i = 0; i < n; i++)
			{
				double x = series[i];
				if (x > hi) hi = x;
				if (x < lo) lo = x;
			}
			if (hi - lo <= 1e-12)
				return 50.0;
			return (series[0] - lo) / (hi - lo) * 100.0;
		}

		public override string DisplayName
		{
			get { return "PAAF MACD 0-100 (" + Fast + "," + Slow + "," + Smooth + " / " + Lookback + ")"; }
		}

		#region Properties

		[Range(1, int.MaxValue)]
		[Display(Name = "MACD Fast", Order = 1, GroupName = "Parameters")]
		public int Fast { get; set; }

		[Range(1, int.MaxValue)]
		[Display(Name = "MACD Slow", Order = 2, GroupName = "Parameters")]
		public int Slow { get; set; }

		[Range(1, int.MaxValue)]
		[Display(Name = "MACD Smooth", Order = 3, GroupName = "Parameters")]
		public int Smooth { get; set; }

		[Range(2, 5000)]
		[Display(Name = "Lookback bars (N)", Order = 4, GroupName = "Parameters", Description = "The Avg line is rescaled between its highest (100) and lowest (0) value of the last N bars. Use the same value as the PAAF strategy.")]
		public int Lookback { get; set; }

		[Range(0, 100)]
		[Display(Name = "High level (short zone)", Order = 5, GroupName = "Parameters")]
		public double HighLevel { get; set; }

		[Range(0, 100)]
		[Display(Name = "Low level (long zone)", Order = 6, GroupName = "Parameters")]
		public double LowLevel { get; set; }

		[XmlIgnore]
		[Display(Name = "Short zone color", Order = 7, GroupName = "Parameters")]
		public Brush ShortZoneColor { get; set; }

		[Browsable(false)]
		public string ShortZoneColorSerialize
		{
			get { return Serialize.BrushToString(ShortZoneColor); }
			set { ShortZoneColor = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Long zone color", Order = 8, GroupName = "Parameters")]
		public Brush LongZoneColor { get; set; }

		[Browsable(false)]
		public string LongZoneColorSerialize
		{
			get { return Serialize.BrushToString(LongZoneColor); }
			set { LongZoneColor = Serialize.StringToBrush(value); }
		}

		#endregion
	}
}
