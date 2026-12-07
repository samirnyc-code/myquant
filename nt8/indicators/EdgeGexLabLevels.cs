// EdgeGexLabLevels.cs — draws Flip / Call Wall / Put Support from Edge GEX Lab
// (github.com/simonro/Edge-GEX-Lab, local-only http://127.0.0.1:8240, NOT gexlog — a
// separate third-party app, see docs/living/handoff.md control-board row #27) as
// independently configurable zones on the ES chart.
//
// Data bridge: scripts/gexlab_edge_export.py polls Edge GEX Lab's /api/map endpoint and
// writes data/gexlab_edge/levels_{TICKER}.json (default SPX — ES and SPX trade in the
// same price neighborhood, same no-conversion convention already used for gexlog's EM
// lines on this chart). This indicator only watches that JSON file (mtime-watched, same
// idiom as WyckoffVPLevels.cs) and re-renders when it changes; it never calls the network
// itself. The exporter must be running (one-shot or --loop) for the file to stay current.
//
// Each of the 3 levels (Flip = nearest zero-gamma crossing, Call Wall, Put Support = put
// wall) is independently configurable: on/off, zone width in price points, label, color,
// opacity — same per-level [Display(...)] property-group idiom SessionSRLevelsV10 uses
// for its per-level styling (see its "14 Custom 1" group).
//
// SCOPE (first cut, per explicit user ask): just these 3 levels as filled zones. NOT yet
// built: all gamma-flip lines (only the nearest is in the export today), regime/coverage/
// vol-drift text box, full net-GEX-by-strike profile, toolbar on/off buttons — all still
// planned per the control-board row.
//
// RULE (CLAUDE.md): lives in nt8/ committed. Deploy to Documents\...\Custom\Indicators\ then F5.
// ⚠ OnRender/SharpDX errors are NOT caught by nt8_compile_check — F5 is the real test.

#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Gui.SuperDom;
using NinjaTrader.Gui.Tools;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.DrawingTools;
using WMBrush = System.Windows.Media.Brush;
using WMColor = System.Windows.Media.Color;
using WMSolidColorBrush = System.Windows.Media.SolidColorBrush;
using D2DSolidColorBrush = SharpDX.Direct2D1.SolidColorBrush;
using SharpDX;
using SharpDX.Direct2D1;
using SharpDX.DirectWrite;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
	public class EdgeGexLabLevels : Indicator
	{
		private DateTime fileStamp = DateTime.MinValue;
		private double? spot, callWall, putWall, flip;
		private string regime = "", asOf = "";

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Name = "EdgeGexLabLevels";
				Description = "Flip / Call Wall / Put Support zones from a local Edge GEX Lab export (scripts/gexlab_edge_export.py).";
				IsOverlay = true;
				IsChartOnly = true;
				DisplayInDataBox = false;
				PaintPriceMarkers = false;

				JsonFilePath = @"C:\Users\Admin\myquant\data\gexlab_edge\levels_SPX.json";

				CallWall_Enabled = true; CallWall_Label = "Call Wall";   CallWall_Color = System.Windows.Media.Brushes.OrangeRed; CallWall_Opacity = 35; CallWall_WidthPoints = 4;
				PutWall_Enabled  = true; PutWall_Label  = "Put Support"; PutWall_Color  = System.Windows.Media.Brushes.LimeGreen; PutWall_Opacity = 35; PutWall_WidthPoints = 4;
				Flip_Enabled     = true; Flip_Label     = "Flip";        Flip_Color     = System.Windows.Media.Brushes.Gold;      Flip_Opacity    = 35; Flip_WidthPoints = 4;

				LabelFontSize = 11;
			}
		}

		// ---- file load (mtime-watched; cheap no-op when unchanged) ----
		private void Reload()
		{
			try
			{
				if (string.IsNullOrEmpty(JsonFilePath) || !File.Exists(JsonFilePath)) return;
				DateTime t = File.GetLastWriteTimeUtc(JsonFilePath);
				if (t == fileStamp) return;
				fileStamp = t;

				string text = File.ReadAllText(JsonFilePath);
				spot = ExtractNumber(text, "spot");
				callWall = ExtractNumber(text, "call_wall");
				putWall = ExtractNumber(text, "put_wall");
				flip = ExtractNumber(text, "flip");
				regime = ExtractString(text, "regime");
				asOf = ExtractString(text, "as_of");
			}
			catch { /* half-written file this render; the exporter writes atomically, next render re-reads */ }
		}

		// Minimal hand-rolled extraction — the exporter writes a flat 8-field object we
		// control on our own side, so a real JSON library is unneeded weight here.
		private static double? ExtractNumber(string json, string key)
		{
			string marker = "\"" + key + "\":";
			int i = json.IndexOf(marker, StringComparison.Ordinal);
			if (i < 0) return null;
			i += marker.Length;
			while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
			int j = i;
			while (j < json.Length && (char.IsDigit(json[j]) || json[j] == '-' || json[j] == '.' || json[j] == '+' || json[j] == 'e' || json[j] == 'E')) j++;
			double v;
			if (double.TryParse(json.Substring(i, j - i).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return v;
			return null;
		}

		private static string ExtractString(string json, string key)
		{
			string marker = "\"" + key + "\":";
			int i = json.IndexOf(marker, StringComparison.Ordinal);
			if (i < 0) return "";
			i = json.IndexOf('"', i + marker.Length);
			if (i < 0) return "";
			int j = json.IndexOf('"', i + 1);
			if (j < 0) return "";
			return json.Substring(i + 1, j - i - 1);
		}

		protected override void OnBarUpdate() { }

		protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
		{
			if (RenderTarget == null || ChartPanel == null) return;
			Reload();

			float panelLeft = (float)ChartPanel.X;
			float panelRight = (float)(ChartPanel.X + ChartPanel.W);

			DrawZone(chartScale, panelLeft, panelRight, CallWall_Enabled, callWall, CallWall_WidthPoints, CallWall_Color, CallWall_Opacity, CallWall_Label);
			DrawZone(chartScale, panelLeft, panelRight, PutWall_Enabled, putWall, PutWall_WidthPoints, PutWall_Color, PutWall_Opacity, PutWall_Label);
			DrawZone(chartScale, panelLeft, panelRight, Flip_Enabled, flip, Flip_WidthPoints, Flip_Color, Flip_Opacity, Flip_Label);
		}

		private void DrawZone(ChartScale chartScale, float left, float right, bool enabled, double? price, double widthPoints, WMBrush brush, int opacityPct, string label)
		{
			if (!enabled || price == null || widthPoints <= 0) return;

			double half = widthPoints / 2.0;
			float yTop = chartScale.GetYByValue(price.Value + half);
			float yBot = chartScale.GetYByValue(price.Value - half);
			if (yBot < yTop) { float tmp = yTop; yTop = yBot; yBot = tmp; }

			Color4 fillColor = ToColor4(brush, opacityPct / 100f);
			Color4 lineColor = ToColor4(brush, Math.Min(1f, opacityPct / 100f + 0.35f));
			var fillBrush = new D2DSolidColorBrush(RenderTarget, fillColor);
			var lineBrush = new D2DSolidColorBrush(RenderTarget, lineColor);
			try
			{
				RenderTarget.FillRectangle(new RectangleF(left, yTop, right - left, Math.Max(1f, yBot - yTop)), fillBrush);
				RenderTarget.DrawLine(new Vector2(left, yTop), new Vector2(right, yTop), lineBrush, 1f);
				RenderTarget.DrawLine(new Vector2(left, yBot), new Vector2(right, yBot), lineBrush, 1f);

				if (!string.IsNullOrEmpty(label))
				{
					TextFormat tf = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Arial", LabelFontSize);
					try
					{
						string text = label + " " + price.Value.ToString("0.##", CultureInfo.InvariantCulture);
						float ty = (yTop + yBot) / 2f - LabelFontSize * 0.6f;
						RenderTarget.DrawText(text, tf, new RectangleF(left + 4f, ty, 260f, LabelFontSize + 6f), lineBrush);
					}
					finally { tf.Dispose(); }
				}
			}
			finally { fillBrush.Dispose(); lineBrush.Dispose(); }
		}

		private static Color4 ToColor4(WMBrush b, float alpha)
		{
			var scb = b as WMSolidColorBrush;
			float a = Math.Max(0f, Math.Min(1f, alpha));
			if (scb == null) return new Color4(0.7f, 0.7f, 0.7f, a);
			WMColor wc = scb.Color;
			return new Color4(wc.R / 255f, wc.G / 255f, wc.B / 255f, a);
		}

		#region Properties

		[Display(Name = "JSON file path", Order = 0, GroupName = "0 Data source", Description = "Written by scripts/gexlab_edge_export.py")]
		public string JsonFilePath { get; set; }

		// ---- Call Wall ----
		[Display(Name = "Enabled", Order = 0, GroupName = "1 Call Wall")] public bool CallWall_Enabled { get; set; }
		[Display(Name = "Label", Order = 1, GroupName = "1 Call Wall")] public string CallWall_Label { get; set; }
		[XmlIgnore] [Display(Name = "Color", Order = 2, GroupName = "1 Call Wall")] public WMBrush CallWall_Color { get; set; }
		[Browsable(false)] public string CallWall_ColorSerialize { get { return Serialize.BrushToString(CallWall_Color); } set { CallWall_Color = Serialize.StringToBrush(value); } }
		[Range(0, 100)] [Display(Name = "Opacity %", Order = 3, GroupName = "1 Call Wall")] public int CallWall_Opacity { get; set; }
		[Range(0.25, 500)] [Display(Name = "Zone width (points)", Order = 4, GroupName = "1 Call Wall")] public double CallWall_WidthPoints { get; set; }

		// ---- Put Support (put wall) ----
		[Display(Name = "Enabled", Order = 0, GroupName = "2 Put Support")] public bool PutWall_Enabled { get; set; }
		[Display(Name = "Label", Order = 1, GroupName = "2 Put Support")] public string PutWall_Label { get; set; }
		[XmlIgnore] [Display(Name = "Color", Order = 2, GroupName = "2 Put Support")] public WMBrush PutWall_Color { get; set; }
		[Browsable(false)] public string PutWall_ColorSerialize { get { return Serialize.BrushToString(PutWall_Color); } set { PutWall_Color = Serialize.StringToBrush(value); } }
		[Range(0, 100)] [Display(Name = "Opacity %", Order = 3, GroupName = "2 Put Support")] public int PutWall_Opacity { get; set; }
		[Range(0.25, 500)] [Display(Name = "Zone width (points)", Order = 4, GroupName = "2 Put Support")] public double PutWall_WidthPoints { get; set; }

		// ---- Flip (nearest zero-gamma) ----
		[Display(Name = "Enabled", Order = 0, GroupName = "3 Flip")] public bool Flip_Enabled { get; set; }
		[Display(Name = "Label", Order = 1, GroupName = "3 Flip")] public string Flip_Label { get; set; }
		[XmlIgnore] [Display(Name = "Color", Order = 2, GroupName = "3 Flip")] public WMBrush Flip_Color { get; set; }
		[Browsable(false)] public string Flip_ColorSerialize { get { return Serialize.BrushToString(Flip_Color); } set { Flip_Color = Serialize.StringToBrush(value); } }
		[Range(0, 100)] [Display(Name = "Opacity %", Order = 3, GroupName = "3 Flip")] public int Flip_Opacity { get; set; }
		[Range(0.25, 500)] [Display(Name = "Zone width (points)", Order = 4, GroupName = "3 Flip")] public double Flip_WidthPoints { get; set; }

		[Range(6, 24)] [Display(Name = "Label font size", Order = 0, GroupName = "4 Display")]
		public int LabelFontSize { get; set; }

		#endregion
	}
}
