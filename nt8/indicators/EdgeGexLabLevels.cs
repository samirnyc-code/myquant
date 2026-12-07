// EdgeGexLabLevels.cs — draws Flip / Call Wall / Put Support from Edge GEX Lab
// (github.com/simonro/Edge-GEX-Lab, local-only http://127.0.0.1:8240, NOT gexlog — a
// separate third-party app, see docs/living/handoff.md control-board row #27) as
// independently configurable zones on the ES chart, plus a VP-style net-GEX-by-strike
// profile histogram.
//
// Data bridge: scripts/gexlab_edge_export.py polls Edge GEX Lab's /api/map endpoint and
// writes data/gexlab_edge/levels_{TICKER}.json (default SPX — ES and SPX trade in the
// same price neighborhood, same no-conversion convention already used for gexlog's EM
// lines on this chart). This indicator only watches that JSON file (mtime-watched, same
// idiom as WyckoffVPLevels.cs) and re-renders when it changes; it never calls the network
// itself. The exporter must be running (one-shot or --loop) for the file to stay current.
//
// Each of the 3 zone levels (Flip = nearest zero-gamma crossing, Call Wall, Put Support =
// put wall) is independently configurable: on/off, zone width in price points, label,
// color, opacity — same per-level [Display(...)] property-group idiom SessionSRLevelsV10
// uses for its per-level styling (see its "14 Custom 1" group). Zones start at the open of
// the chart's CURRENT trading day (tracked via SessionIterator off the primary Bars, same
// "first bar of this chart's ETH session" idiom as V10's _primaryDayOpenBar — see its
// comment on Bars.TradingHours being the 23h Globex/ETH template), not the whole visible
// chart width, so old sessions aren't tinted by today's levels.
//
// Labels are drawn separately from the zone fill: right-aligned near the panel edge, full
// opacity regardless of the zone's own (usually low) fill opacity, de-collided top-to-
// bottom with a leader line back to the zone when pushed — same idiom as
// WyckoffVPLevels.cs's DrawLabels (chart-label-no-overlap is a hard rule here).
//
// GEX profile has TWO render modes, toggled live (Split button), both fed by the
// exporter's "strikes" flat (strike, call_gex, put_gex) triplets:
//   Net (default): one bar per strike, single direction off the chart's right edge,
//     colored by net sign — simplest to read at a glance as a chart overlay.
//   Split: a two-sided diverging bar — calls (green) extend right from a zero-line,
//     puts (purple) extend left from the SAME zero-line, matching Edge GEX Lab's own
//     "GEX BY STRIKE" browser chart. The zero-line sits a fixed width in from the
//     chart's right edge.
// The exporter pre-filters which strikes are included to a %-of-spot band (2/5/10%, or
// auto — same widest-that-fits-under-80-bars algorithm as the web app's own LiveMap.tsx
// autoRange) so the ladder doesn't massively outnumber what the browser itself shows.
//
// Chart-toolbar buttons (a "GEX Lab" header label, pushed well clear of whatever's
// already on the toolbar, then everything below): 0DTE/+1d/+2d/+3d/+4d/+7d/All (which
// expiries feed the map), 2%/5%/10% (click again to return to auto), Levels/Bars (master
// show/hide, independent of each level's own Enabled property in the Properties
// dialog), and Split (toggles the GEX profile between Net and the two-sided chart).
//
// SCOPE still not built (deferred, per the control-board row): all gamma-flip lines (only
// the nearest is in the export today), regime/coverage/vol-drift text box.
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
using System.Windows;
using System.Windows.Controls;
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
		private double[] strikesFlat = new double[0];

		// ---- current-trading-day open bar (zones start here, not at the chart's left edge) ----
		private SessionIterator _dayIter;
		private DateTime _curTradingDay = NinjaTrader.Core.Globals.MinDate;
		private int _ethDayStartBar = -1;

		private struct ZoneLabel { public float trueY; public float y; public string text; public WMBrush brush; }
		private readonly List<ZoneLabel> _labels = new List<ZoneLabel>();

		// ---- chart-toolbar controls (writes control_{Ticker}.json; the exporter reads it
		// next pull and re-queries Edge GEX Lab's /api/map with the matching expiries=
		// filter and pre-filters "strikes" to the chosen %-of-spot band before writing —
		// see scripts/gexlab_edge_export.py) ----
		private Chart _chartWindow;
		private bool _buttonsAdded;
		// -1 = "All" (every available expiry combined) — matches the exporter's own
		// default (confirmed live against the browser's actual SPX session, which has
		// every expiry individually selected, not the fresh-ticker nearest-only default).
		private static readonly int[] DteValues = { 0, 1, 2, 3, 4, 7, -1 };
		private static readonly string[] DteLabels = { "0DTE", "+1d", "+2d", "+3d", "+4d", "+7d", "All" };
		private Button[] _dteButtons;
		private int _curMaxDte = -1;

		private static readonly int[] BandValues = { 2, 5, 10 };
		private Button[] _bandButtons;
		private int? _curBandPct = null;  // null = auto (exporter picks, same algorithm as the web app)

		// Master show/hide — independent of the per-level Enabled properties in the
		// Properties dialog, a quick toolbar kill switch layered on top (same idea as
		// PATsProfile's "VP = master kill" button).
		private Button _levelsButton, _barsButton;
		private bool _levelsVisible = true, _barsVisible = true;

		// Profile render mode — session-only (not written to control_{Ticker}.json, the
		// exporter already ships both call_gex and put_gex; this is purely a local choice
		// of how to draw them). Default Net: one bar per strike, single direction, colored
		// by net sign — user's call after comparing both ("I think Net is better"). Split:
		// the two-sided diverging bar (calls right/puts left of a zero-line), matching the
		// browser's own "GEX BY STRIKE" chart.
		private Button _splitButton, _headerLabel;
		private bool _splitMode = false;

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Name = "EdgeGexLabLevels";
				Description = "Flip / Call Wall / Put Support zones + GEX-by-strike profile from a local Edge GEX Lab export (scripts/gexlab_edge_export.py).";
				IsOverlay = true;
				IsChartOnly = true;
				DisplayInDataBox = false;
				PaintPriceMarkers = false;

				Ticker = "SPX";
				JsonFilePath = @"C:\Users\Admin\myquant\data\gexlab_edge\levels_SPX.json";

				CallWall_Enabled = true; CallWall_Label = "Call Wall";   CallWall_Color = System.Windows.Media.Brushes.OrangeRed; CallWall_Opacity = 35; CallWall_WidthPoints = 4;
				PutWall_Enabled  = true; PutWall_Label  = "Put Support"; PutWall_Color  = System.Windows.Media.Brushes.LimeGreen; PutWall_Opacity = 35; PutWall_WidthPoints = 4;
				Flip_Enabled     = true; Flip_Label     = "Flip";        Flip_Color     = System.Windows.Media.Brushes.Gold;      Flip_Opacity    = 35; Flip_WidthPoints = 4;

				Profile_Enabled = false;
				Profile_PosColor = System.Windows.Media.Brushes.LimeGreen;
				Profile_NegColor = System.Windows.Media.Brushes.MediumPurple;
				Profile_Opacity = 70;
				Profile_WidthPx = 140;

				LabelFontSize = 11;
			}
			else if (State == State.DataLoaded)
			{
				_dayIter = new SessionIterator(Bars);
			}
			else if (State == State.Realtime)
			{
				if (ChartControl != null && !_buttonsAdded)
					ChartControl.Dispatcher.InvokeAsync((Action)(() => { AddButtons(); }));
			}
			else if (State == State.Terminated)
			{
				if (_chartWindow != null && ChartControl != null)
					ChartControl.Dispatcher.InvokeAsync((Action)(() => { RemoveButtons(); }));
			}
		}

		// ---- chart-toolbar buttons: which expiries + %-of-spot band feed the export, plus
		// two quick master show/hide switches ----
		private void AddButtons()
		{
			_chartWindow = Window.GetWindow(ChartControl.Parent) as Chart;
			if (_chartWindow == null) return;

			var style = new Style(typeof(Button));
			style.Setters.Add(new Setter(Button.FontSizeProperty, 11.0));
			style.Setters.Add(new Setter(Button.MarginProperty, new Thickness(1, 0, 1, 0)));
			style.Setters.Add(new Setter(Button.PaddingProperty, new Thickness(4, 1, 4, 1)));

			// Group header, pushed well clear of whatever's already on the toolbar (large
			// left margin — Add() already appends to the end of Chart.MainMenu, an
			// ObservableCollection<object> rendered in insertion order, so everything below
			// lands to the right of it and of anything added before us).
			_headerLabel = new Button
			{
				Content = "GEX Lab", IsEnabled = false, FontSize = 11, FontWeight = FontWeights.Bold,
				Margin = new Thickness(40, 0, 6, 0), Padding = new Thickness(2, 1, 2, 1),
				Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0),
				Foreground = System.Windows.Media.Brushes.LightGray
			};
			_chartWindow.MainMenu.Add(_headerLabel);

			_dteButtons = new Button[DteLabels.Length];
			for (int i = 0; i < DteLabels.Length; i++)
			{
				var b = new Button { Content = DteLabels[i], Style = style, Tag = i };
				b.Click += DteButtonClick;
				_chartWindow.MainMenu.Add(b);
				_dteButtons[i] = b;
			}

			_bandButtons = new Button[BandValues.Length];
			for (int i = 0; i < BandValues.Length; i++)
			{
				var b = new Button { Content = BandValues[i] + "%", Style = style, Tag = i };
				b.Click += BandButtonClick;
				_chartWindow.MainMenu.Add(b);
				_bandButtons[i] = b;
			}

			_levelsButton = new Button { Content = "Levels", Style = style };
			_levelsButton.Click += LevelsButtonClick;
			_chartWindow.MainMenu.Add(_levelsButton);

			_barsButton = new Button { Content = "Bars", Style = style };
			_barsButton.Click += BarsButtonClick;
			_chartWindow.MainMenu.Add(_barsButton);

			_splitButton = new Button { Content = "Split", Style = style };
			_splitButton.Click += SplitButtonClick;
			_chartWindow.MainMenu.Add(_splitButton);

			UpdateButtonVisuals();
			_buttonsAdded = true;
		}

		private void RemoveButtons()
		{
			if (_headerLabel != null) _chartWindow.MainMenu.Remove(_headerLabel);
			if (_dteButtons != null)
				foreach (Button b in _dteButtons)
					if (b != null) { _chartWindow.MainMenu.Remove(b); b.Click -= DteButtonClick; }
			if (_bandButtons != null)
				foreach (Button b in _bandButtons)
					if (b != null) { _chartWindow.MainMenu.Remove(b); b.Click -= BandButtonClick; }
			if (_levelsButton != null) { _chartWindow.MainMenu.Remove(_levelsButton); _levelsButton.Click -= LevelsButtonClick; }
			if (_barsButton != null) { _chartWindow.MainMenu.Remove(_barsButton); _barsButton.Click -= BarsButtonClick; }
			if (_splitButton != null) { _chartWindow.MainMenu.Remove(_splitButton); _splitButton.Click -= SplitButtonClick; }
		}

		private void DteButtonClick(object sender, RoutedEventArgs e)
		{
			var b = sender as Button;
			if (b == null) return;
			_curMaxDte = DteValues[(int)b.Tag];
			WriteControl();
			UpdateButtonVisuals();
		}

		private void BandButtonClick(object sender, RoutedEventArgs e)
		{
			var b = sender as Button;
			if (b == null) return;
			int idx = (int)b.Tag;
			// click the already-active band again to go back to auto
			_curBandPct = (_curBandPct == BandValues[idx]) ? (int?)null : BandValues[idx];
			WriteControl();
			UpdateButtonVisuals();
		}

		private void LevelsButtonClick(object sender, RoutedEventArgs e)
		{
			_levelsVisible = !_levelsVisible;
			UpdateButtonVisuals();
			ForceRefresh();
		}

		private void BarsButtonClick(object sender, RoutedEventArgs e)
		{
			_barsVisible = !_barsVisible;
			UpdateButtonVisuals();
			ForceRefresh();
		}

		private void SplitButtonClick(object sender, RoutedEventArgs e)
		{
			_splitMode = !_splitMode;
			UpdateButtonVisuals();
			ForceRefresh();
		}

		private void UpdateButtonVisuals()
		{
			if (_dteButtons != null)
				for (int i = 0; i < _dteButtons.Length; i++)
					HighlightToggle(_dteButtons[i], DteValues[i] == _curMaxDte);
			if (_bandButtons != null)
				for (int i = 0; i < _bandButtons.Length; i++)
					HighlightToggle(_bandButtons[i], _curBandPct == BandValues[i]);
			if (_levelsButton != null) HighlightToggle(_levelsButton, _levelsVisible);
			if (_barsButton != null) HighlightToggle(_barsButton, _barsVisible);
			if (_splitButton != null) HighlightToggle(_splitButton, _splitMode);
		}

		private static void HighlightToggle(Button b, bool active)
		{
			b.Background = active ? System.Windows.Media.Brushes.DodgerBlue : System.Windows.Media.Brushes.Transparent;
			b.Foreground = active ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Gray;
			b.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
		}

		// Writes data/gexlab_edge/control_{Ticker}.json next to JsonFilePath. Not atomic
		// (unlike Reload()'s read side) — this only fires on a user click, not a hot loop,
		// so the brief non-atomic window is an acceptable tradeoff for staying simple.
		private void WriteControl()
		{
			try
			{
				string dir = Path.GetDirectoryName(JsonFilePath);
				string path = Path.Combine(dir, "control_" + Ticker.ToUpperInvariant() + ".json");
				string json = "{\"max_dte\": " + _curMaxDte.ToString(CultureInfo.InvariantCulture)
					+ ", \"band_pct\": " + (_curBandPct.HasValue ? _curBandPct.Value.ToString(CultureInfo.InvariantCulture) : "null") + "}";
				File.WriteAllText(path, json);
			}
			catch { /* best-effort; next click retries */ }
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
				strikesFlat = ParseStrikes(text);
			}
			catch { /* half-written file this render; the exporter writes atomically, next render re-reads */ }
		}

		// Minimal hand-rolled extraction — the exporter writes a flat object plus one flat
		// numeric array we control on our own side, so a real JSON library is unneeded weight.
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

		// "strikes": [6570.0, 20224.49, -4189687.12, 6575.0, 11034.57, -60193335.61, ...] —
		// flat (strike, call_gex, put_gex) triplets, not an array of objects, specifically
		// so this is a plain comma-split instead of a real JSON array-of-arrays parse.
		private static double[] ParseStrikes(string json)
		{
			string marker = "\"strikes\":";
			int i = json.IndexOf(marker, StringComparison.Ordinal);
			if (i < 0) return new double[0];
			i = json.IndexOf('[', i + marker.Length);
			if (i < 0) return new double[0];
			int j = json.IndexOf(']', i + 1);
			if (j < 0) return new double[0];
			string inner = json.Substring(i + 1, j - i - 1).Trim();
			if (inner.Length == 0) return new double[0];
			string[] parts = inner.Split(',');
			var list = new List<double>(parts.Length);
			foreach (string p in parts)
			{
				double v;
				if (double.TryParse(p.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out v)) list.Add(v);
			}
			return list.ToArray();
		}

		protected override void OnBarUpdate()
		{
			if (_dayIter == null) return;
			DateTime tradingDay;
			try { tradingDay = _dayIter.GetTradingDay(Time[0]); }
			catch { return; }
			if (tradingDay != _curTradingDay)
			{
				_curTradingDay = tradingDay;
				_ethDayStartBar = CurrentBar;
			}
		}

		protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
		{
			if (RenderTarget == null || ChartPanel == null) return;
			Reload();

			float panelLeft = (float)ChartPanel.X;
			float panelRight = (float)(ChartPanel.X + ChartPanel.W);

			float zoneLeft = panelLeft;
			if (_ethDayStartBar >= 0)
			{
				zoneLeft = chartControl.GetXByBarIndex(ChartBars, _ethDayStartBar);
				zoneLeft = Math.Max(panelLeft, Math.Min(panelRight, zoneLeft));
			}

			if (_barsVisible)
			{
				if (_splitMode) DrawProfileSplit(chartScale, panelRight);
				else DrawProfileNet(chartScale, panelRight);
			}

			if (_levelsVisible)
			{
				_labels.Clear();
				DrawZone(chartScale, zoneLeft, panelRight, CallWall_Enabled, callWall, CallWall_WidthPoints, CallWall_Color, CallWall_Opacity, CallWall_Label);
				DrawZone(chartScale, zoneLeft, panelRight, PutWall_Enabled, putWall, PutWall_WidthPoints, PutWall_Color, PutWall_Opacity, PutWall_Label);
				DrawZone(chartScale, zoneLeft, panelRight, Flip_Enabled, flip, Flip_WidthPoints, Flip_Color, Flip_Opacity, Flip_Label);
				DrawRightLabels(panelRight);
			}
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
			}
			finally { fillBrush.Dispose(); lineBrush.Dispose(); }

			if (!string.IsNullOrEmpty(label))
			{
				float mid = (yTop + yBot) / 2f;
				_labels.Add(new ZoneLabel { trueY = mid, y = mid, text = label + " " + price.Value.ToString("0.##", CultureInfo.InvariantCulture), brush = brush });
			}
		}

		// Right-aligned, full opacity (independent of the zone fill's own opacity — that's
		// the point: the zone can stay faint while its label stays readable), de-collided
		// top-to-bottom with a leader line when pushed off its true level.
		private void DrawRightLabels(float panelRight)
		{
			if (_labels.Count == 0) return;
			_labels.Sort(delegate (ZoneLabel a, ZoneLabel b) { return a.trueY.CompareTo(b.trueY); });
			float gap = LabelFontSize + 6f;
			for (int i = 1; i < _labels.Count; i++)
			{
				ZoneLabel L = _labels[i];
				float minY = _labels[i - 1].y + gap;
				if (L.y < minY) { L.y = minY; _labels[i] = L; }
			}

			float colW = LabelFontSize * 11f;
			float x = panelRight - colW - 6f;
			TextFormat tf = new TextFormat(NinjaTrader.Core.Globals.DirectWriteFactory, "Arial", LabelFontSize);
			try
			{
				foreach (ZoneLabel L in _labels)
				{
					if (Math.Abs(L.y - L.trueY) > 1.5f)
					{
						var leaderBrush = new D2DSolidColorBrush(RenderTarget, ToColor4(L.brush, 0.6f));
						try { RenderTarget.DrawLine(new Vector2(panelRight - 2f, L.trueY), new Vector2(x + colW, L.y + LabelFontSize * 0.5f), leaderBrush, 0.6f); }
						finally { leaderBrush.Dispose(); }
					}
					var textBrush = new D2DSolidColorBrush(RenderTarget, ToColor4(L.brush, 1f));
					try { RenderTarget.DrawText(L.text, tf, new RectangleF(x, L.y, colW, LabelFontSize + 6f), textBrush); }
					finally { textBrush.Dispose(); }
				}
			}
			finally { tf.Dispose(); }
		}

		// VP-style single bar per strike: one direction, width proportional to |net_gex|,
		// colored by sign (green = call-dominated, purple = put-dominated) — simpler to
		// read at a glance as a chart overlay than the two-sided version, the user's
		// preferred default after comparing both.
		private void DrawProfileNet(ChartScale chartScale, float panelRight)
		{
			if (!Profile_Enabled || strikesFlat.Length < 6) return;

			double maxAbs = 0;
			for (int i = 0; i + 2 < strikesFlat.Length; i += 3)
				maxAbs = Math.Max(maxAbs, Math.Abs(strikesFlat[i + 1] + strikesFlat[i + 2]));
			if (maxAbs <= 0) return;

			double stepPoints = Math.Abs(strikesFlat[3] - strikesFlat[0]);
			if (stepPoints <= 0) stepPoints = 5.0;
			float rowH = Math.Abs(chartScale.GetYByValue(0.0) - chartScale.GetYByValue(stepPoints));
			if (rowH < 1f) rowH = 1f;

			var posBrush = new D2DSolidColorBrush(RenderTarget, ToColor4(Profile_PosColor, Profile_Opacity / 100f));
			var negBrush = new D2DSolidColorBrush(RenderTarget, ToColor4(Profile_NegColor, Profile_Opacity / 100f));
			try
			{
				for (int i = 0; i + 2 < strikesFlat.Length; i += 3)
				{
					double strike = strikesFlat[i];
					double netGex = strikesFlat[i + 1] + strikesFlat[i + 2];
					float y = chartScale.GetYByValue(strike);
					float w = (float)(Profile_WidthPx * Math.Abs(netGex) / maxAbs);
					var brush = netGex >= 0 ? posBrush : negBrush;
					RenderTarget.FillRectangle(new RectangleF(panelRight - w, y - rowH / 2f, w, Math.Max(1f, rowH - 0.5f)), brush);
				}
			}
			finally { posBrush.Dispose(); negBrush.Dispose(); }
		}

		// Two-sided diverging bar per strike — calls (green) extend right from a zero-line,
		// puts (purple) extend left from the SAME zero-line — same visual convention as
		// Edge GEX Lab's own "GEX BY STRIKE" browser chart. The zero-line sits
		// Profile_WidthPx in from the chart's right edge (a fixed-width lane hugging the
		// right side, per explicit ask), not centered on the whole chart.
		private void DrawProfileSplit(ChartScale chartScale, float panelRight)
		{
			if (!Profile_Enabled || strikesFlat.Length < 6) return;

			double maxAbs = 0;
			for (int i = 1; i + 1 < strikesFlat.Length; i += 3)
			{
				maxAbs = Math.Max(maxAbs, Math.Abs(strikesFlat[i]));
				maxAbs = Math.Max(maxAbs, Math.Abs(strikesFlat[i + 1]));
			}
			if (maxAbs <= 0) return;

			double stepPoints = Math.Abs(strikesFlat[3] - strikesFlat[0]);
			if (stepPoints <= 0) stepPoints = 5.0;
			float rowH = Math.Abs(chartScale.GetYByValue(0.0) - chartScale.GetYByValue(stepPoints));
			if (rowH < 1f) rowH = 1f;

			float zeroX = panelRight - Profile_WidthPx;

			var posBrush = new D2DSolidColorBrush(RenderTarget, ToColor4(Profile_PosColor, Profile_Opacity / 100f));
			var negBrush = new D2DSolidColorBrush(RenderTarget, ToColor4(Profile_NegColor, Profile_Opacity / 100f));
			var axisBrush = new D2DSolidColorBrush(RenderTarget, ToColor4(System.Windows.Media.Brushes.Gray, 0.5f));
			try
			{
				RenderTarget.DrawLine(new Vector2(zeroX, (float)ChartPanel.Y), new Vector2(zeroX, (float)(ChartPanel.Y + ChartPanel.H)), axisBrush, 1f);

				for (int i = 0; i + 2 < strikesFlat.Length; i += 3)
				{
					double strike = strikesFlat[i];
					double callGex = strikesFlat[i + 1];
					double putGex = strikesFlat[i + 2];
					float y = chartScale.GetYByValue(strike);
					float wCall = (float)(Profile_WidthPx * Math.Abs(callGex) / maxAbs);
					float wPut = (float)(Profile_WidthPx * Math.Abs(putGex) / maxAbs);
					RenderTarget.FillRectangle(new RectangleF(zeroX, y - rowH / 2f, wCall, Math.Max(1f, rowH - 0.5f)), posBrush);
					RenderTarget.FillRectangle(new RectangleF(zeroX - wPut, y - rowH / 2f, wPut, Math.Max(1f, rowH - 0.5f)), negBrush);
				}
			}
			finally { posBrush.Dispose(); negBrush.Dispose(); axisBrush.Dispose(); }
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

		[Display(Name = "Ticker", Order = 1, GroupName = "0 Data source", Description = "Must match the exporter's --ticker; used to name control_{Ticker}.json for the toolbar buttons.")]
		public string Ticker { get; set; }

		// ---- Call Wall ----
		[Display(Name = "Enabled", Order = 0, GroupName = "1 Call Wall")] public bool CallWall_Enabled { get; set; }
		[Display(Name = "Label", Order = 1, GroupName = "1 Call Wall")] public string CallWall_Label { get; set; }
		[XmlIgnore] [Display(Name = "Color", Order = 2, GroupName = "1 Call Wall")] public WMBrush CallWall_Color { get; set; }
		[Browsable(false)] public string CallWall_ColorSerialize { get { return Serialize.BrushToString(CallWall_Color); } set { CallWall_Color = Serialize.StringToBrush(value); } }
		[Range(0, 100)] [Display(Name = "Zone opacity %", Order = 3, GroupName = "1 Call Wall")] public int CallWall_Opacity { get; set; }
		[Range(0.25, 500)] [Display(Name = "Zone width (points)", Order = 4, GroupName = "1 Call Wall")] public double CallWall_WidthPoints { get; set; }

		// ---- Put Support (put wall) ----
		[Display(Name = "Enabled", Order = 0, GroupName = "2 Put Support")] public bool PutWall_Enabled { get; set; }
		[Display(Name = "Label", Order = 1, GroupName = "2 Put Support")] public string PutWall_Label { get; set; }
		[XmlIgnore] [Display(Name = "Color", Order = 2, GroupName = "2 Put Support")] public WMBrush PutWall_Color { get; set; }
		[Browsable(false)] public string PutWall_ColorSerialize { get { return Serialize.BrushToString(PutWall_Color); } set { PutWall_Color = Serialize.StringToBrush(value); } }
		[Range(0, 100)] [Display(Name = "Zone opacity %", Order = 3, GroupName = "2 Put Support")] public int PutWall_Opacity { get; set; }
		[Range(0.25, 500)] [Display(Name = "Zone width (points)", Order = 4, GroupName = "2 Put Support")] public double PutWall_WidthPoints { get; set; }

		// ---- Flip (nearest zero-gamma) ----
		[Display(Name = "Enabled", Order = 0, GroupName = "3 Flip")] public bool Flip_Enabled { get; set; }
		[Display(Name = "Label", Order = 1, GroupName = "3 Flip")] public string Flip_Label { get; set; }
		[XmlIgnore] [Display(Name = "Color", Order = 2, GroupName = "3 Flip")] public WMBrush Flip_Color { get; set; }
		[Browsable(false)] public string Flip_ColorSerialize { get { return Serialize.BrushToString(Flip_Color); } set { Flip_Color = Serialize.StringToBrush(value); } }
		[Range(0, 100)] [Display(Name = "Zone opacity %", Order = 3, GroupName = "3 Flip")] public int Flip_Opacity { get; set; }
		[Range(0.25, 500)] [Display(Name = "Zone width (points)", Order = 4, GroupName = "3 Flip")] public double Flip_WidthPoints { get; set; }

		// ---- GEX-by-strike profile (two-sided diverging bar, matches the browser's own "GEX BY STRIKE" chart) ----
		[Display(Name = "Enabled", Order = 0, GroupName = "4 GEX Profile")] public bool Profile_Enabled { get; set; }
		[XmlIgnore] [Display(Name = "Calls color", Order = 1, GroupName = "4 GEX Profile")] public WMBrush Profile_PosColor { get; set; }
		[Browsable(false)] public string Profile_PosColorSerialize { get { return Serialize.BrushToString(Profile_PosColor); } set { Profile_PosColor = Serialize.StringToBrush(value); } }
		[XmlIgnore] [Display(Name = "Puts color", Order = 2, GroupName = "4 GEX Profile")] public WMBrush Profile_NegColor { get; set; }
		[Browsable(false)] public string Profile_NegColorSerialize { get { return Serialize.BrushToString(Profile_NegColor); } set { Profile_NegColor = Serialize.StringToBrush(value); } }
		[Range(0, 100)] [Display(Name = "Opacity %", Order = 3, GroupName = "4 GEX Profile")] public int Profile_Opacity { get; set; }
		[Range(20, 600)] [Display(Name = "Max bar width per side (px)", Order = 4, GroupName = "4 GEX Profile")] public int Profile_WidthPx { get; set; }

		[Range(6, 24)] [Display(Name = "Label font size", Order = 0, GroupName = "5 Display")]
		public int LabelFontSize { get; set; }

		#endregion
	}
}
