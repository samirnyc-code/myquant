#region Using declarations
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.DrawingTools;
#endregion

// EmaFailedL2V3
// Breakout through the EMA from a local extreme, then a failed Low 1 / failed Low 2
// (bull) or failed High 1 / failed High 2 (bear).
//
// Bull sequence (bear is the mirror image):
//   1. Extreme   : a bar whose low is the lowest of the last ExtremeLookback bars and is below the EMA.
//   2. Pullback  : a later bar trades below the previous bar's low. Every following bar that does not
//                  trade above the pullback bar's high becomes the new pullback bar (inside bars too).
//   3. fL1       : price trades above the high of the pullback bar. Label goes on the pullback bar.
//                  An outside pullback bar that traded below the previous low first and then above
//                  the previous high (live tick order / IBS) is the fL1 inside that bar.
//                  Can happen before or after the EMA breakout.
//   4. Breakout  : any bar since the extreme has closed above the EMA (needed before step 5).
//                  If the second pullback comes before the breakout, the setup is over (no fL2).
//   5. fL2       : after the fL1, price trades below the previous bar's low again -> ALERT.
//                  An outside bar that completes the fL1 and also trades below the previous bar's low
//                  is the fL2 bar itself. If that previous bar is the fL1 bar, only when the fL1
//                  was completed first (live tick order / IBS on historical bars).
//                  If the fL2 bar trades below the previous bar's low and then above its high
//                  (outside bar), the fL2 has already failed inside that bar: setup complete.
//                  Every bar that does not trade above the fL2 bar's high becomes the new fL2 bar
//                  (walks forward), inside bars included. Re-alert only when the bar made a lower low.
//   6. Done      : price trades above the high of the current fL2 bar (optional trigger alert).
//
// Micro DB / DT: before an fL1/fL2 (fH1/fH2), two adjacent bars with exactly the same low (bull) /
// high (bear), where the bar to their left has a lower low (higher high) and the bar to their right
// has an equal or higher low (equal or lower high), are boxed. This IS counted/read as that signal --
// labelled "(fL1)"/"(fH1)" or "(fL2)"/"(fH2)" (in parens, yellow by default), matching whichever search
// found it (fL1: between the extreme and the fL1 bar; fL2: between the fL1 and the fL2 bar) -- NOT the
// old plain "mDB"/"mDT" text. The real fL1/fL2 (fH1/fH2) label still gets placed separately wherever the
// normal walk-forward logic ends up, unchanged -- this is an additional, earlier marker at the micro-
// pattern location, not a replacement for the real one. Every such pair before the label is marked (box
// one bar wider on each side); the marks follow the label when the fL2 walks forward.
//
// A setup is cancelled when price goes beyond the extreme. Once an fL2 has fired, a new
// ExtremeLookback low starts a fresh setup; the live fL2 keeps walking on its own until it triggers.
//
// Countertrend filter (optional, OFF by default): ported from the project's web backtest
// (lib/emaFailedL2.mjs / boot.ts / route.ts, 2026-12-05/06 research). Gates ONLY the final
// trigger alert (step 6, "Done" -- the real trade-entry-equivalent event) on whether the setup
// is countertrend to a second, slower EMA (Trend EMA, default 200-period): long only kept when
// that EMA is falling, short only when it's rising. The fL1/fL2 setup detection and the "set up"
// / "walked forward" alerts are completely unaffected either way -- this only decides whether the
// final trigger is flagged/alerted as a validated, tradeable one. See Triggered() below.
//
// Clean failed/invalidated setup labels (optional, OFF by default): when a setup never
// reaches step 6 (invalidated by price, timed out via MaxSetupBars, or ended by a second
// pullback before any EMA breakout), its fL1/fH1 or fL2/fH2 label is removed -- UNLESS that
// label currently has a micro DB/DT box, in which case the label is recolored yellow instead
// of removed (a micro pattern on a failed setup is itself worth flagging). See
// HandleFailedSetup() below. Independent of the countertrend filter above.

// Parent namespace, NOT NinjaTrader.NinjaScript.Indicators: NT8's own auto-
// generated factory-method code (the "#region NinjaScript generated code"
// block it appends after compiling) splits across THREE sibling namespaces --
// NinjaTrader.NinjaScript.Indicators, .MarketAnalyzerColumns, .Strategies --
// each referencing this property's type bare in its own generated method
// signatures. C#'s enclosing-namespace lookup makes a type declared directly
// in NinjaTrader.NinjaScript visible, unqualified, from all three of those
// child namespaces with no `using` needed; a type declared in just
// .Indicators is only visible to code already inside .Indicators (which is
// why moving it there from a class-nested enum fixed ONE of the three CS0246
// "ScalpSizeMode could not be found" errors but not the other two).
namespace NinjaTrader.NinjaScript
{
    public enum ScalpSizeMode { FixedTicks, AbrMultiple }
}

namespace NinjaTrader.NinjaScript.Indicators
{
    public class EmaFailedL2V3 : Indicator
    {
        private const int Idle    = 0;
        private const int SeekPb  = 1; // waiting for the first pullback bar
        private const int Pb1     = 2; // pullback bar found, waiting for price to go above it (fL1)
        private const int SeekL2  = 3; // fL1 done, waiting for the next pullback bar
        private const int Signal2 = 4; // fL2 live, walks forward until price goes above it
        private const int Done    = 5;

        // One open scalp simulation per triggered fL2/fH2 (type "fL2"/"fH2") or
        // live-detected micro DB/DT pattern (type "mDB"/"mDT", see CheckLiveMicro).
        // ALL THREE of entry/stop/target require trading 1t THROUGH the nominal
        // level before counting as filled (this project's "+1-tick-through" fill-
        // realism convention, see the EFL2 web research -- touch-fill alone is
        // optimistic) -- "always required", not a toggle. Nom* are the clean
        // trader-facing order prices (SB extreme +/-1t, target = entry+ScalpTicks);
        // EntryPx/StopPx/TargetPx are the through-adjusted levels actually used to
        // resolve win/loss (each one more tick further than its Nom* counterpart).
        private class OpenTrade
        {
            public int    Id;          // setup Id for fL2/fH2 (ties to tradeOutcome + DrawLabel's tag);
                                        // a synthetic negative id for mDB/mDT (never recolors a label)
            public int    Dir;
            public string Type;        // "fL2" / "fH2" / "mDB" / "mDT"
            public int    AnchorIdx;   // SB (or micro-pair) bar
            public bool   Rth;
            public double NomEntry, NomStop, NomTarget;     // display prices
            public double EntryPx, StopPx, TargetPx;        // through-adjusted fill/trigger levels
            public double ScalpTicksUsed;   // whatever ScalpTicks resolved to AT OPEN TIME (fixed or
                                             // ABR(AbrPeriod)-derived) -- win $ uses this, not a live
                                             // re-read of the property, so a later ABR move or a mode
                                             // switch mid-session can't retroactively change a booked win
            public Setup  Snap;        // only set for fL2/fH2 -- DrawLabel's MarkMicro needs real
                                        // ExtIdx/Fl1TrigIdx/MicroTags, not a bare {Id,Dir} stub; null
                                        // for mDB/mDT (RecolorMicro handles those instead, see below)
            public int    ParentSetupId;   // mDB/mDT only -- the setup whose micro tag namespace this is
            public string MicroPhase;      // mDB/mDT only -- "1" or "2" (which search found it), null for fL2/fH2
            public double MicroLevel;      // mDB/mDT only -- the pair's price level, for RecolorMicro
        }

        private class TradeRecord
        {
            public DateTime Time;
            public string   Type;
            public bool     Win;
            public bool     Rth;
            public double   EntryPx, TargetPx, StopPx;   // nominal, trader-facing order prices
            public double   Pnl;                         // $ realized, fixed at resolution time
                                                           // (not recomputed later if ScalpTicks changes)
        }

        private class SessionBucket
        {
            public DateTime SessionDate;
            public System.Collections.Generic.List<TradeRecord> Trades = new System.Collections.Generic.List<TradeRecord>();
        }

        private class Setup
        {
            public int    Dir;              // +1 bull (failed lows), -1 bear (failed highs)
            public int    Phase;
            public int    Id;
            public int    ExtIdx;
            public double ExtPrice;
            public bool   Crossed;
            public int    PbIdx;
            public System.Collections.Generic.List<string> MicroTags;   // draw tags of the mDB/mDT marks
            public int    Fl1TrigIdx;
            public int    LastAlertBar = -1;
            // Separate per-label flags, NOT one sticky bool: the "2" label walks
            // forward and MarkMicro re-scans fresh (clearing its own old boxes)
            // on every redraw, so whether a micro box exists at the CURRENT fL2
            // position can change bar to bar. A single sticky flag would wrongly
            // stay true forever after any one walk-step that happened to have a
            // micro pair, even once the label has moved past it.
            public bool   HasMicroFl1;
            public bool   HasMicroFl2;
            public int    Fl1LabelIdx = -1;   // bar idx the "1" label is currently drawn at, -1 = not drawn
            public int    Fl2LabelIdx = -1;   // bar idx the "2" label is currently drawn at, -1 = not drawn
        }

        private EMA    ema;
        private EMA    emaTrend;
        private Setup  bull;
        private Setup  bear;
        private System.Collections.Generic.List<Setup> detached;   // live fL2s handed over when a new setup started
        private int    setupCounter;
        private int    lastProcessed;
        private double eps;
        private string soundPath;

        // live order tracking for the forming bar: did it trade below the previous low
        // before it traded above the previous high?
        private int    obBar = -1;
        private bool   obLowBroke;
        private bool   obHighBroke;
        private bool   obLowFirst;
        private SimpleFont labelFont;
        private Brush      stripeDoneBrush;
        private Brush      stripeLiveBrush;
        private Series<double> signal;

        // Only-last-setup-this-session declutter: tracks every setup that has had
        // a label drawn in whichever session is CURRENTLY being processed (today's
        // live session, or -- while walking historical bars -- whichever day is
        // currently the one unfolding). Each new label hides every other entry's
        // labels/breakout line, keeping just the newest visible; the whole list is
        // restored (redrawn) the moment that session ends, so a closed session is
        // always left showing every setup it had -- only the still-forming session
        // is ever decluttered.
        private Data.SessionIterator _sessionIt;
        private System.Collections.Generic.List<Setup> sessionSetups;     // the currently-visible trailing window
        private System.Collections.Generic.List<Setup> sessionAllSetups;  // every setup this session, window or not

        // 4t-scalp win/loss tracking (see OpenTrade). tradeOutcome is keyed by
        // setup Id and persists for the indicator's whole lifetime (not session-
        // scoped) so a resolved color survives session-restore redraws.
        private System.Collections.Generic.List<OpenTrade> openTrades;
        private System.Collections.Generic.Dictionary<int, Brush> tradeOutcome;
        private System.Collections.Generic.Dictionary<string, Brush> microOutcome;   // mDB/mDT win/loss, keyed by the micro draw tag
        private int microTradeCounter;   // synthetic negative OpenTrade.Id source for mDB/mDT
        private SimpleFont tileFont;

        // Every session's trade log (see SessionBucket/DrawStatsTile). A new
        // bucket is pushed at the same session boundary the declutter feature
        // uses, but independent of whether that feature's toggle is on. Only the
        // LAST (current/live) bucket is ever displayed in the tile -- older ones
        // stay logged here in memory, just not shown (user call: tile = this
        // session only).
        private System.Collections.Generic.List<SessionBucket> allSessions;

        // RTH/ETH split: same proven SessionIterator+TradingHours idiom as
        // SessionSRLevelsV10.cs's _rthMembershipIter/ConvertToRthTz (deliberately
        // NOT a hand-rolled HH:mm comparison -- this machine's clock/timezone is
        // known not to match the user's, see CLAUDE.md; TradingHours is NT8's own
        // DST/holiday-aware resolution, not ours to get wrong).
        private TradingHours    _rthHours;
        private Data.SessionIterator _rthMembershipIter;
        private bool            _rthOk;
        private TimeZoneInfo    _displayTz;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name                     = "EmaFailedL2V3";
                Description              = "EMA breakout from a local extreme, then failed Low 1 / failed Low 2 (and the bear mirror)";
                Calculate                = Calculate.OnPriceChange;
                IsOverlay                = true;
                DisplayInDataBox         = true;
                DrawOnPricePanel         = true;
                PaintPriceMarkers        = false;
                IsSuspendedWhileInactive = false;   // keep alerting when the chart tab is hidden

                ExtremeLookback     = 10;
                EmaPeriod           = 20;
                BreakoutCloseAbr    = 0;
                AbrPeriod           = 8;
                MaxSetupBars        = 30;
                ShowBull            = true;
                ShowBear            = true;
                ShowFl1             = true;

                AlertOnFl2          = true;
                AlertOnWalk         = true;
                AlertOnTrigger      = false;
                AlertSound          = "Alert2.wav";

                LabelTextBrush      = Brushes.Black;
                LabelOutlineBrush   = Brushes.SlateBlue;
                LabelFillBrush      = Brushes.White;
                Label2FillBrush     = Brushes.White;
                LabelFillOpacity    = 100;
                LabelFontSize       = 12;
                LabelOffset         = 18;

                ShowBreakoutLine    = true;
                BullLineBrush       = Brushes.ForestGreen;
                BearLineBrush       = Brushes.Red;
                BreakoutLineWidth   = 3;

                ShowMicro           = true;
                ShowMicroLabel      = true;
                MicroTolTicks       = 0;
                MicroBoxTicks       = 6;
                MicroFillBrush      = Brushes.Yellow;
                MicroTextBrush      = Brushes.Yellow;
                MicroOpacity        = 70;
                MicroLabelOffset    = 45;

                ShowOutsideStripe   = true;
                StripeDoneBrush     = Brushes.Gold;
                StripeLiveBrush     = Brushes.DarkOrange;
                StripeWidth         = 8;
                StripeOpacity       = 50;

                TrendFilterOn       = false;
                TrendEmaPeriod      = 200;
                TrendSlopeLookback  = 10;
                ShowTrendMarker     = true;

                CleanFailedLabels     = false;
                FailedMicroLabelBrush = Brushes.Yellow;

                OnlyLastSetupLiveSession = true;
                VisibleSetupsThisSession = 2;

                ShowSessionStatsTile = true;
                StatsTilePosition    = TextPosition.TopRight;
                StatsTileFontSize    = 16;
                ScalpMode            = ScalpSizeMode.FixedTicks;
                ScalpTicks           = 4;
                ScalpAbrMultiple     = 1.0;
                StopAbrMultiple      = 1.0;
                MaxSessionsInTile    = 4;
                RthTemplateName      = "CME US Index Futures RTH";
                WinBrush             = Brushes.Lime;
                LossBrush            = Brushes.Red;

                ArrowOnlyMode        = false;

                AddPlot(Brushes.Blue, "EMA");
                AddPlot(Brushes.DarkOrange, "TrendEMA");
            }
            else if (State == State.DataLoaded)
            {
                ema           = EMA(EmaPeriod);
                emaTrend      = EMA(TrendEmaPeriod);
                signal        = new Series<double>(this);
                bull          = new Setup { Dir = 1,  Phase = Idle };
                bear          = new Setup { Dir = -1, Phase = Idle };
                detached      = new System.Collections.Generic.List<Setup>();
                sessionSetups    = new System.Collections.Generic.List<Setup>();
                sessionAllSetups = new System.Collections.Generic.List<Setup>();
                _sessionIt       = new Data.SessionIterator(Bars);
                openTrades       = new System.Collections.Generic.List<OpenTrade>();
                tradeOutcome     = new System.Collections.Generic.Dictionary<int, Brush>();
                microOutcome     = new System.Collections.Generic.Dictionary<string, Brush>();
                microTradeCounter = 0;
                allSessions      = new System.Collections.Generic.List<SessionBucket>();
                setupCounter  = 0;
                lastProcessed = -1;
                eps           = TickSize * 0.5;
                soundPath     = Path.Combine(NinjaTrader.Core.Globals.InstallDir, "sounds", AlertSound ?? string.Empty);
                labelFont     = new SimpleFont("Arial", LabelFontSize) { Bold = true };
                tileFont      = new SimpleFont("Consolas", StatsTileFontSize) { Bold = false };
                stripeDoneBrush = Faded(StripeDoneBrush);
                stripeLiveBrush = Faded(StripeLiveBrush);

                _displayTz = NinjaTrader.Core.Globals.GeneralOptions.TimeZoneInfo;
                try
                {
                    _rthHours = TradingHours.Get(RthTemplateName);
                    if (_rthHours == null) throw new Exception("template not found");
                    _rthMembershipIter = new Data.SessionIterator(_rthHours);
                    _rthOk = true;
                }
                catch (Exception ex)
                {
                    Print("EmaFailedL2V3: WARNING - RTH template '" + RthTemplateName + "' did not resolve (" + ex.Message + "). RTH/ETH split disabled; every trade will log as ETH.");
                    _rthOk = false;
                }
            }
        }

        protected override void OnBarUpdate()
        {
            Values[0][0] = ema[0];
            Values[1][0] = emaTrend[0];

            if (Calculate == Calculate.OnBarClose)
            {
                signal[0] = 0;
                ProcessClosedBar(CurrentBar);
                return;
            }

            // OnPriceChange / OnEachTick: the bar logic runs once on each completed bar,
            // and the fL2 alert can fire on the tick that trades through the previous bar.
            if (IsFirstTickOfBar)
            {
                signal[0] = 0;
                ProcessClosedBar(CurrentBar - 1);
            }

            // Tick-exact scalp resolution: live and tick-replay both fire this
            // method on every actual trade price, in true chronological order,
            // so whichever level (stop/target) a trade's price crosses FIRST is
            // resolved correctly with zero same-bar ambiguity -- no IBS guess
            // needed. Plain (non-tick-replay) historical bars never reach here
            // (OnBarUpdate only fires once per bar then), so they still fall
            // back to CheckOpenTrades' bar-aggregate + IBS tie-break below.
            if ((Bars.IsTickReplay || State == State.Realtime) && openTrades.Count > 0)
                CheckOpenTradesTick(Close[0]);

            if (State == State.Realtime && CurrentBar > ExtremeLookback)
            {
                TrackBreakOrder();
                foreach (Setup t in detached)
                    if ((t.Dir > 0 && ShowBull) || (t.Dir < 0 && ShowBear))
                        CheckIntrabar(t, CurrentBar);
                if (ShowBull) CheckIntrabar(bull, CurrentBar);
                if (ShowBear) CheckIntrabar(bear, CurrentBar);
            }
        }

        // ---------- bar-by-bar state machine ----------

        private void ProcessClosedBar(int i)
        {
            if (i <= lastProcessed || i < ExtremeLookback)
                return;
            lastProcessed = i;

            if (allSessions.Count == 0)
                allSessions.Add(new SessionBucket { SessionDate = Time.GetValueAt(i).Date });

            // Bars.IsFirstBarOfSession is known to misfire mid-session on this
            // platform (see CumulativeDelta.cs's 2026-11-06 fix) -- SessionIterator
            // is the reliable alternative already used elsewhere in nt8/indicators.
            // Detection itself always runs (not gated by OnlyLastSetupLiveSession)
            // so a new session bucket always starts even with that toggle off.
            if (i > 0 && _sessionIt.IsNewSession(Time.GetValueAt(i), true))
            {
                if (OnlyLastSetupLiveSession)
                    RestoreSessionSetups();
                allSessions.Add(new SessionBucket { SessionDate = Time.GetValueAt(i).Date });
                _sessionIt.GetNextSession(Time.GetValueAt(i), true);
            }

            ProcessDetached(i);              // before the main setups, so a fresh detach is not stepped twice
            if (ShowBull) Step(bull, i);
            if (ShowBear) Step(bear, i);
            CheckOpenTrades(i);              // after Step, so a trade opened by Triggered() on bar i is checked against bar i too
            DrawStatsTile();
        }

        // Tick-exact resolution (live + tick replay, see the OnBarUpdate call
        // site): called on every actual traded price, in true chronological
        // order, so a single tick can cross at most one of stop/target -- never
        // both -- and whichever one it is IS the real fill order, no guessing.
        private void CheckOpenTradesTick(double price)
        {
            for (int k = openTrades.Count - 1; k >= 0; k--)
            {
                OpenTrade t = openTrades[k];
                bool hitStop   = t.Dir > 0 ? price <= t.StopPx   + eps : price >= t.StopPx   - eps;
                bool hitTarget = t.Dir > 0 ? price >= t.TargetPx - eps : price <= t.TargetPx + eps;
                if (!hitStop && !hitTarget)
                    continue;
                ResolveTrade(t, hitTarget);
                openTrades.RemoveAt(k);
            }
        }

        // Resolves every open 4t-scalp simulation still open against bar i's
        // range. This only ever runs for genuinely non-tick-replay historical
        // bars -- live and tick-replay data resolves every trade tick-exactly
        // in CheckOpenTradesTick above well before its bar even closes. A bar
        // that touches both stop and target here gets the same close-position
        // (IBS) tie-break already used elsewhere in this file for outside-bar
        // order (PullbackFirst) -- there is no per-tick price stream at all for
        // plain historical bars, so this is the best available approximation,
        // not a tick-exact fill order.
        private void CheckOpenTrades(int i)
        {
            for (int k = openTrades.Count - 1; k >= 0; k--)
            {
                OpenTrade t = openTrades[k];
                double hi = High.GetValueAt(i), lo = Low.GetValueAt(i);
                bool hitStop   = t.Dir > 0 ? lo <= t.StopPx   + eps : hi >= t.StopPx   - eps;
                bool hitTarget = t.Dir > 0 ? hi >= t.TargetPx - eps : lo <= t.TargetPx + eps;
                if (!hitStop && !hitTarget)
                    continue;

                bool win;
                if (hitStop && hitTarget)
                {
                    double ibs = hi > lo ? (Close.GetValueAt(i) - lo) / (hi - lo) : 0.5;
                    bool stopFirst = t.Dir > 0 ? ibs > 0.5 : ibs <= 0.5;
                    win = !stopFirst;
                }
                else
                {
                    win = hitTarget;
                }

                ResolveTrade(t, win);
                openTrades.RemoveAt(k);
            }
        }

        // Opens one scalp simulation anchored at bar idx (the SB for fL2/fH2, or
        // the micro-pair's own bar for mDB/mDT). ALL THREE of entry/stop/target
        // require 1t THROUGH their nominal level before counting as filled/hit --
        // "always required" (this project's fill-realism convention), not a
        // toggle. Nom* stay the clean trader-facing order prices for the log;
        // EntryPx/StopPx/TargetPx are the through-adjusted levels actually tested
        // by CheckOpenTradesTick/CheckOpenTrades. id/snap: pass the setup's real
        // Id + Detach(s) for fL2/fH2 (so a resolution can recolor its label via
        // DrawLabel); pass null snap for mDB/mDT (nothing to recolor, log-only)
        // -- those get a synthetic negative id so they can never collide with
        // (or accidentally recolor) a real setup's label.
        private void OpenTradeFrom(int idx, int dir, string type, int id, Setup snap,
                                    int parentSetupId = 0, string microPhase = null, double microLevel = double.NaN)
        {
            double oppExt = OppSide(idx, dir);
            double pbExt  = PbSide(idx, dir);
            double scalpTicks = EffectiveScalpTicks(idx);
            double nomEntry  = oppExt + dir * TickSize;

            // The anchor bar (idx) can itself be an outside bar relative to the
            // bar before it (the Pb1/SecondPullback same-bar branches let the SB
            // equal the trigger bar) -- its own PbSide is then an outlier range,
            // not a real structural stop reference, so a plain 1t-beyond-it stop
            // comes out distorted/too wide. Use an ABR-based offset instead in
            // that case (same "don't let one outlier bar set the scale" idea
            // AvgBarRange already uses for BreakoutCloseAbr, which is why it
            // deliberately excludes bar idx itself from its own average).
            bool anchorIsOutsideBar = idx > 0 && PullbackBar(idx, dir) && Failed(idx, idx - 1, dir);
            double stopTicks = 1;
            if (anchorIsOutsideBar)
            {
                stopTicks = Math.Max(1, Math.Round(AvgBarRange(idx) * StopAbrMultiple / TickSize));
            }
            double nomStop   = pbExt - dir * stopTicks * TickSize;
            double nomTarget = nomEntry + dir * scalpTicks * TickSize;

            openTrades.Add(new OpenTrade
            {
                Id = id, Dir = dir, Type = type, AnchorIdx = idx, Snap = snap,
                Rth = IsRth(Time.GetValueAt(idx)),
                NomEntry = nomEntry, NomStop = nomStop, NomTarget = nomTarget,
                EntryPx  = nomEntry  + dir * TickSize,          // +1t through
                StopPx   = nomStop   - dir * TickSize,          // +1t through
                TargetPx = nomTarget + dir * TickSize,          // +1t through
                ScalpTicksUsed = scalpTicks,
                ParentSetupId = parentSetupId, MicroPhase = microPhase, MicroLevel = microLevel
            });
        }

        // ScalpSizeMode.FixedTicks: just ScalpTicks, unchanged. AbrMultiple:
        // ScalpAbrMultiple * the average High-Low range of the AbrPeriod bars
        // before idx (the SAME AvgBarRange already used by BreakoutCloseAbr --
        // "ABR(8)" with the default AbrPeriod=8), converted to a tick count and
        // rounded to the nearest whole tick (min 1 -- a 0-tick target is nonsensical).
        private double EffectiveScalpTicks(int idx)
        {
            if (ScalpMode == ScalpSizeMode.FixedTicks)
                return ScalpTicks;
            double abrTicks = AvgBarRange(idx) * ScalpAbrMultiple / TickSize;
            return Math.Max(1, Math.Round(abrTicks));
        }

        // Shared by both resolution paths: recolors the fL2/fH2 label (lime/red
        // BACKGROUND, not text -- see DrawLabel) or the mDB/mDT micro box/label
        // (see RecolorMicro) -- "take the trade" applies equally to both, not
        // just a silent background simulation -- then logs the trade into the
        // current session's bucket.
        private void ResolveTrade(OpenTrade t, bool win)
        {
            if (t.Snap != null)
            {
                tradeOutcome[t.Id] = win ? WinBrush : LossBrush;
                DrawLabel(t.Snap, "2", t.AnchorIdx);
            }
            else if (t.MicroPhase != null)
            {
                RecolorMicro(t, win ? WinBrush : LossBrush);
            }

            double tickValue = TickSize * Instrument.MasterInstrument.PointValue;
            double pnl;
            if (win)
            {
                pnl = t.ScalpTicksUsed * tickValue;
            }
            else
            {
                // through-adjusted risk: nominal entry-to-stop distance +2t (1t
                // through each side) -- matches OpenTradeFrom's EntryPx/StopPx.
                double riskTicks = Math.Abs(t.NomEntry - t.NomStop) / TickSize + 2;
                pnl = -riskTicks * tickValue;
            }

            if (allSessions.Count == 0)
                allSessions.Add(new SessionBucket { SessionDate = Time.GetValueAt(t.AnchorIdx).Date });
            allSessions[allSessions.Count - 1].Trades.Add(new TradeRecord
            {
                Time = Time.GetValueAt(t.AnchorIdx), Type = t.Type, Win = win, Rth = t.Rth,
                EntryPx = t.NomEntry, TargetPx = t.NomTarget, StopPx = t.NomStop, Pnl = pnl
            });
        }

        // Recolors a resolved mDB/mDT micro pattern's box + "(fL1)"/"(fL2)" text
        // in place (same tag as CheckLiveMicro originally drew, reconstructed
        // from ParentSetupId/MicroPhase/AnchorIdx(=k)/MicroLevel -- the OpenTrade
        // itself has no Setup reference to redraw from, by design). The color is
        // also stashed in microOutcome so MarkMicro's later bulk rescan (real
        // label confirm, session-restore) redraws this SAME tag with the
        // resolved color instead of clobbering it back to the plain MicroFillBrush.
        private void RecolorMicro(OpenTrade t, Brush brush)
        {
            string tag = "EFL2_mic_" + (t.Dir > 0 ? "B" : "T") + "_" + t.ParentSetupId + "_" + t.MicroPhase + "_" + t.AnchorIdx;
            microOutcome[tag] = brush;
            int k = t.AnchorIdx;
            double p = t.MicroLevel;
            Draw.Rectangle(this, tag + "_box", false,
                           CurrentBar - (k - 2), p,
                           CurrentBar - (k + 1), p + t.Dir * MicroBoxTicks * TickSize,
                           Brushes.Transparent, brush, MicroOpacity);
            if (ShowMicroLabel)
                Draw.Text(this, tag, false, "(" + (t.Dir > 0 ? "fL" : "fH") + t.MicroPhase + ")",
                          CurrentBar - k, p, t.Dir > 0 ? -MicroLabelOffset : MicroLabelOffset,
                          brush, labelFont, TextAlignment.Center,
                          Brushes.Goldenrod, brush, 100);
        }

        // RTH/ETH membership -- same proven idiom as SessionSRLevelsV10.cs's
        // _rthMembershipIter/ConvertToRthTz (TradingHours-resolved, DST/holiday-
        // aware; deliberately not a hand-rolled HH:mm compare -- see field comment).
        private DateTime ConvertToRthTz(DateTime t)
        {
            if (_rthHours == null)
                return t;
            TimeZoneInfo rthTz = _rthHours.TimeZoneInfo;
            return rthTz.Equals(_displayTz) ? t : TimeZoneInfo.ConvertTime(t, _displayTz, rthTz);
        }

        private bool IsRth(DateTime barTime)
        {
            if (!_rthOk || _rthMembershipIter == null)
                return false;
            DateTime tRth = ConvertToRthTz(barTime);
            if (_rthMembershipIter.IsNewSession(tRth, true))
                _rthMembershipIter.GetNextSession(tRth, true);
            return tRth >= _rthMembershipIter.ActualSessionBegin && tRth <= _rthMembershipIter.ActualSessionEnd;
        }

        // Single tile, current session only, summary counts only -- no per-trade
        // rows (user call: just PnL + W/L counts, not the individual trades).
        // ALL/RTH/ETH are genuinely all-inclusive (fL2/fH2 + mDB/mDT combined);
        // MICRO is an additional informational breakout, not an exclusion.
        private void DrawStatsTile()
        {
            RemoveDrawObject("EFL2_stats_tile");      // old single-tile tag name
            for (int k = 0; k < 4; k++)
                RemoveDrawObject("EFL2_stats_tile_" + k);   // leftover 4-corner tags from an earlier version

            if (!ShowSessionStatsTile || allSessions.Count == 0)
                return;

            SessionBucket sess = allSessions[allSessions.Count - 1];
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.AppendFormat("=== {0:yyyy-MM-dd} (live) ===\n", sess.SessionDate);
            AppendBucketSummary(sb, "ALL",   sess.Trades, null,  null);
            AppendBucketSummary(sb, "RTH",   sess.Trades, true,  null);
            AppendBucketSummary(sb, "ETH",   sess.Trades, false, null);
            AppendBucketSummary(sb, "MICRO", sess.Trades, null,  true);

            Draw.TextFixed(this, "EFL2_stats_tile", sb.ToString(), StatsTilePosition,
                           Brushes.White, tileFont,
                           Brushes.DimGray, new SolidColorBrush(Color.FromArgb(220, 15, 18, 22)), 90);
        }

        // rthFilter: null = all trades, true = RTH only, false = ETH only.
        // microFilter: null = don't care, true = mDB/mDT only, false = fL2/fH2 only.
        private void AppendBucketSummary(System.Text.StringBuilder sb, string label,
                                          System.Collections.Generic.List<TradeRecord> trades,
                                          bool? rthFilter, bool? microFilter)
        {
            int wins = 0, losses = 0;
            double grossWin = 0, grossLoss = 0, net = 0;
            foreach (TradeRecord r in trades)
            {
                if (rthFilter.HasValue && r.Rth != rthFilter.Value)
                    continue;
                bool isMicro = r.Type == "mDB" || r.Type == "mDT";
                if (microFilter.HasValue && isMicro != microFilter.Value)
                    continue;
                if (r.Win) { wins++; grossWin += r.Pnl; } else { losses++; grossLoss += -r.Pnl; }
                net += r.Pnl;
            }
            int    total = wins + losses;
            double wr    = total > 0 ? 100.0 * wins / total : 0.0;
            // 0 trades is undefined, not "0.00" -- that reads as "all losing"
            // when it actually means "no data", which is its own kind of wrong.
            string pfText;
            if (total == 0)
                pfText = "--";
            else if (grossLoss > 0)
                pfText = (grossWin / grossLoss).ToString("F2");
            else
                pfText = grossWin > 0 ? "inf" : "0.00";
            sb.AppendFormat("{0,-5}: {1}W {2}L ({3:F0}% WR)  net {4}  PF {5}\n",
                             label, wins, losses, wr, net.ToString("+$0.00;-$0.00;$0.00"), pfText);
        }

        private void Step(Setup s, int i)
        {
            CheckLiveMicro(s, i);
            int d = s.Dir;

            // price went beyond the extreme -> the setup is void. It never
            // reached step 6 (Triggered), so this is a FAILED setup for the
            // CleanFailedLabels feature -- handle it before any same-bar
            // restart check below can reset the setup's label-tracking fields.
            if (IsActive(s) && Beyond(PbSide(i, d), s.ExtPrice, d))
            {
                s.Phase = Idle;
                HandleFailedSetup(s);
            }

            // setup took too long to reach the fL2 -- also a failed (never
            // triggered) setup.
            if (MaxSetupBars > 0 && (s.Phase == SeekPb || s.Phase == Pb1 || s.Phase == SeekL2)
                && i - s.ExtIdx > MaxSetupBars)
            {
                s.Phase = Idle;
                HandleFailedSetup(s);
            }

            // a new local extreme starts a new setup (only once the current one has produced its fL2).
            // A live fL2 is handed over to the detached list so it keeps walking until it triggers.
            if ((s.Phase == Idle || s.Phase == Signal2 || s.Phase == Done) && IsExtreme(i, d))
            {
                if (s.Phase == Signal2)
                {
                    Setup live = Detach(s);
                    StepDetached(live, i);
                    if (live.Phase == Signal2)
                        detached.Add(live);
                }
                Start(s, i);
                return;
            }

            if (s.Phase == Idle || s.Phase == Done)
                return;

            bool crossedBefore = s.Crossed;

            switch (s.Phase)
            {
                case SeekPb:
                    if (i > s.ExtIdx && PullbackBar(i, d))
                    {
                        s.PbIdx = i;
                        s.Phase = Pb1;
                        InBarFl1(s, i);
                    }
                    break;

                case Pb1:
                    if (Failed(i, s.PbIdx, d))
                    {
                        if (ShowFl1)
                            DrawLabel(s, "1", s.PbIdx);
                        s.Fl1TrigIdx = i;
                        s.Phase      = SeekL2;

                        // outside bar: the same bar that completes the fL1 also trades through
                        // the previous bar, so it can be the second pullback as well.
                        //  - previous bar is a later bar than the fL1 bar: yes
                        //  - previous bar IS the fL1 bar: only if the fL1 was completed first
                        //    (live tick order / IBS). If it traded through the fL1 bar's low
                        //    first, that was still the first pullback going deeper.
                        if (PullbackBar(i, d))
                        {
                            if (i - 1 > s.PbIdx)
                                SecondPullback(s, i, crossedBefore);
                            else if (!PullbackFirst(i, d))
                                SecondPullback(s, i, crossedBefore);   // draws its own stripe
                            else
                                DrawStripe(s, i, true);
                        }
                    }
                    else
                    {
                        // not failed: this bar becomes the new pullback bar (walk forward),
                        // whether it pushed further or was an inside bar
                        s.PbIdx = i;
                        if (PullbackBar(i, d))
                            InBarFl1(s, i);
                    }
                    break;

                case SeekL2:
                    if (i > s.Fl1TrigIdx && PullbackBar(i, d))
                        SecondPullback(s, i, crossedBefore);
                    break;

                case Signal2:
                    SignalStep(s, i);
                    break;
            }

            if (!s.Crossed && ClosedBeyondEma(i, d))
            {
                s.Crossed = true;
                if (s.Phase != Done && s.Phase != Idle)
                    DrawBreakout(s, i);
            }
        }

        private void SecondPullback(Setup s, int i, bool crossedBefore)
        {
            s.PbIdx = i;
            if (!crossedBefore)
            {
                s.Phase = Done;                          // second pullback came before any EMA breakout: setup over
                HandleFailedSetup(s);                    // never triggered -- only fL1 exists at this point (if any)
                return;
            }
            s.Phase = Signal2;
            DrawLabel(s, "2", i);
            signal[CurrentBar - i] = s.Dir;
            if (AlertOnFl2)
                FireAlert(s, i, "set up");

            // outside bar: traded below the previous bar's low first, then above its high
            // -> the fL2 failed inside this same bar, so it is complete
            if (Failed(i, i - 1, s.Dir))
            {
                bool done = PullbackFirst(i, s.Dir);
                DrawStripe(s, i, done);
                if (done)
                    Triggered(s, i);
            }
        }

        // racing stripe through an outside bar where the break-order rule was applied:
        // first colour  = pullback side broke first (fL2 failed inside the bar, or just a deeper fL1 pullback)
        // second colour = other side broke first (bar is the live fL2 signal bar)
        private void DrawStripe(Setup s, int i, bool done)
        {
            if (!ShowOutsideStripe)
                return;
            double pad = 2 * TickSize;
            Draw.Line(this, "EFL2_ob_" + s.Dir + "_" + i, false,
                      CurrentBar - i, High.GetValueAt(i) + pad,
                      CurrentBar - i, Low.GetValueAt(i) - pad,
                      done ? stripeDoneBrush : stripeLiveBrush,
                      DashStyleHelper.Solid, StripeWidth);
        }

        // Countertrend gate applied HERE (and only here) -- at the moment price
        // actually takes out the fL2/fH2 bar, i.e. the real trade-entry-equivalent
        // event (see the header's step 6, "Done"). This is exactly where the web
        // backtest's entries[] array is built from (lib/emaFailedL2.mjs), and
        // s.PbIdx at THIS point is the FINAL signal bar (it can walk forward
        // before triggering), matching the backtest's signalIdx exactly. The
        // earlier "set up" (AlertOnFl2) and "walked forward" (AlertOnWalk) alerts
        // are NOT gated -- they describe the setup existing, not trade eligibility,
        // the same display-fidelity-vs-tradable distinction this project uses
        // throughout (see lib/emaFailedL2.mjs's own header comment).
        private void Triggered(Setup s, int i)
        {
            s.Phase = Done;

            // SB == EB: the signal bar IS this trigger bar. Happens in exactly
            // one branch -- SecondPullback's same-bar outside-bar completion
            // (s.PbIdx is set to i at the top of that function, then Triggered
            // fires if the pullback side broke first within that SAME bar).
            // SignalStep's own Triggered() call can never hit this -- s.PbIdx
            // there is always a prior bar, reassigned to i only in the NOT-
            // triggered branch. This project's own prior EFL2 research already
            // found this exact shape (entry price AND the trigger decision both
            // depending on a bar's own not-yet-known range at the moment it
            // would fire live) and excluded it, not just widened its stop --
            // see HANDOFF.md's "EB IBS" bug in the success repo. Checkable the
            // instant Triggered() fires (same bar, no lookahead): skip the
            // trade entirely. The label/stripe from SecondPullback still drew
            // (reference only); no scalp simulation, no "triggered" alert, no
            // CT/WT marker for a trade that was never opened.
            if (s.PbIdx == i)
                return;

            OpenTradeFrom(s.PbIdx, s.Dir, Fl2Name(s.Dir), s.Id, Detach(s));

            bool keep = !TrendFilterOn || IsCountertrend(s.Dir, s.PbIdx);
            if (ShowTrendMarker && TrendFilterOn)
                DrawTrendMarker(s, i, keep);
            if (AlertOnTrigger && State == State.Realtime && keep)
                Alert("EFL2_trig_" + s.Dir + "_" + i, Priority.Medium,
                      string.Format("{0} {1} triggered", Instrument.MasterInstrument.Name, Fl2Name(s.Dir)),
                      soundPath, 0, Brushes.Black, s.Dir > 0 ? Brushes.LimeGreen : Brushes.Red);
        }

        // Marks the triggered bar CT (lime) when countertrend to the Trend EMA
        // (the validated, kept case) or WT (gray) when with-trend (the case the
        // filter would exclude). Purely visual -- drawn regardless of AlertOnTrigger,
        // so a discretionary trader with alerts off can still see it on the chart.
        private void DrawTrendMarker(Setup s, int i, bool keep)
        {
            double px  = PbSide(i, s.Dir);
            double pad = 3 * TickSize;
            double y   = s.Dir > 0 ? px - pad : px + pad;
            Draw.Text(this, "EFL2_trend_" + s.Dir + "_" + i, false, keep ? "CT" : "WT",
                      CurrentBar - i, y, 0,
                      keep ? Brushes.Lime : Brushes.Gray, labelFont, TextAlignment.Center,
                      Brushes.Transparent, Brushes.Transparent, 0);
        }

        // Called whenever a setup ends WITHOUT ever reaching step 6 (Triggered)
        // -- invalidated by price, timed out (MaxSetupBars), or ended by a
        // second pullback before any EMA breakout. Only active when
        // CleanFailedLabels is on (default off -- this changes what stays on
        // the chart, so it's opt-in like every other filter in this project).
        //
        // Checks whichever label this setup actually has AT THE POINT OF
        // FAILURE (fL2 if it got that far, else fL1) and its OWN micro flag
        // (HasMicroFl2 / HasMicroFl1 respectively -- never a combined flag,
        // see the Setup class comment). If that label currently has a micro
        // DB/DT box, the label is RECOLORED yellow (FailedMicroLabelBrush)
        // instead of removed -- the micro pattern on a failed setup is itself
        // a diagnostic signal worth keeping visible, not hiding. Otherwise the
        // label (and any of its micro boxes) is removed outright.
        private void HandleFailedSetup(Setup s)
        {
            if (!CleanFailedLabels)
                return;
            if (s.Fl2LabelIdx >= 0)
            {
                if (s.HasMicroFl2)
                    DrawLabel(s, "2", s.Fl2LabelIdx, FailedMicroLabelBrush);
                else
                    RemoveSetupLabels(s);
            }
            else if (s.Fl1LabelIdx >= 0)
            {
                if (s.HasMicroFl1)
                    DrawLabel(s, "1", s.Fl1LabelIdx, FailedMicroLabelBrush);
                else
                    RemoveSetupLabels(s);
            }
            // neither label exists yet (failed before any pullback bar was even
            // found) -- nothing to clean up or recolor.
        }

        // Removes the fL1/fH1 and fL2/fH2 label draw objects for this setup
        // (RemoveDrawObject on a tag that doesn't exist is a no-op, same
        // assumption MarkMicro's own cleanup above already relies on) plus
        // every micro DB/DT box ever recorded for it, so a deleted label never
        // leaves an orphaned micro box pointing at empty space.
        private void RemoveSetupLabels(Setup s)
        {
            RemoveDrawObject("EFL2_" + (s.Dir > 0 ? "fL1" : "fH1") + "_" + s.Id);
            RemoveDrawObject("EFL2_" + (s.Dir > 0 ? "fL2" : "fH2") + "_" + s.Id);
            if (s.MicroTags != null)
                foreach (string tag in s.MicroTags)
                {
                    RemoveDrawObject(tag);
                    RemoveDrawObject(tag + "_box");
                }
        }

        // Only-last-setup-this-session declutter (see field comment). Hides a
        // superseded setup's labels/micro boxes + breakout line -- everything
        // keyed by this setup's Id. Outside-bar stripes and the CT/WT trigger
        // marker are keyed by bar index, not Id, and are deliberately left
        // alone (minor decorations, not the setup markers themselves).
        private void HideSetup(Setup s)
        {
            RemoveSetupLabels(s);
            RemoveDrawObject("EFL2_bo_" + s.Id);
        }

        // Called from DrawLabel every time any fL1/fL2 (fH1/fH2) label is drawn.
        // sessionSetups holds, in oldest-to-newest order, the setups CURRENTLY
        // VISIBLE (the trailing window) in the session being processed right now.
        // sessionAllSetups holds EVERY setup from this session, window or not --
        // pushing a setup out of the visible window only hides it, it is never
        // dropped from sessionAllSetups, so a full restore at session-end can
        // bring back everything that session ever had, not just the last window.
        // An update to a setup already tracked (walk-forward, fL1->fL2) refreshes
        // its snapshot in place in both lists; a brand-new setup is appended to
        // both, then the window is trimmed down to VisibleSetupsThisSession.
        private void TrackSessionSetup(Setup s)
        {
            for (int k = 0; k < sessionAllSetups.Count; k++)
                if (sessionAllSetups[k].Id == s.Id)
                {
                    sessionAllSetups[k] = Detach(s);
                    for (int j = 0; j < sessionSetups.Count; j++)
                        if (sessionSetups[j].Id == s.Id) { sessionSetups[j] = sessionAllSetups[k]; break; }
                    return;
                }

            Setup snap = Detach(s);
            sessionAllSetups.Add(snap);
            sessionSetups.Add(snap);
            while (sessionSetups.Count > Math.Max(1, VisibleSetupsThisSession))
            {
                HideSetup(sessionSetups[0]);
                sessionSetups.RemoveAt(0);
            }
        }

        // Session just ended -- redraw EVERY setup this session ever had (not just
        // whatever was still in the visible window) at full visibility, then clear
        // both lists so the new session starts clean.
        private bool restoringSession;

        private void RestoreSessionSetups()
        {
            restoringSession = true;   // DrawLabel must not re-hide while we're restoring
            foreach (Setup s in sessionAllSetups)
            {
                if (s.Fl1LabelIdx >= 0) DrawLabel(s, "1", s.Fl1LabelIdx);
                if (s.Fl2LabelIdx >= 0) DrawLabel(s, "2", s.Fl2LabelIdx);
            }
            sessionAllSetups.Clear();
            sessionSetups.Clear();
            restoringSession = false;
        }

        private void TrackBreakOrder()
        {
            if (CurrentBar != obBar)
            {
                obBar       = CurrentBar;
                obLowBroke  = false;
                obHighBroke = false;
                obLowFirst  = false;
            }
            if (!obLowBroke && Low[0] < Low[1] - eps)
            {
                obLowBroke = true;
                obLowFirst = !obHighBroke;
            }
            if (!obHighBroke && High[0] > High[1] + eps)
                obHighBroke = true;
        }

        // for an outside bar: was the pullback side (low for bull, high for bear) broken first?
        // Live: from the recorded tick order. Historical: from the IBS
        // (close in the upper half -> traded below the prior bar first, otherwise above it first).
        private bool PullbackFirst(int i, int d)
        {
            bool lowFirst;
            if (i == obBar && obLowBroke && obHighBroke)
                lowFirst = obLowFirst;
            else
            {
                double h = High.GetValueAt(i), l = Low.GetValueAt(i);
                double ibs = h > l ? (Close.GetValueAt(i) - l) / (h - l) : 0.5;
                lowFirst = ibs > 0.5;
            }
            return d > 0 ? lowFirst : !lowFirst;
        }

        // outside pullback bar: traded below the previous bar's low first, then above its high
        // -> the L1 failed inside this bar: fL1 on this bar
        private void InBarFl1(Setup s, int i)
        {
            if (!Failed(i, i - 1, s.Dir))
                return;
            bool pbFirst = PullbackFirst(i, s.Dir);
            DrawStripe(s, i, pbFirst);
            if (!pbFirst)
                return;                                  // high came first: bar is just the pullback bar
            if (ShowFl1)
                DrawLabel(s, "1", i);
            s.Fl1TrigIdx = i;
            s.Phase      = SeekL2;
        }

        // live fL2: trigger when price goes beyond the signal bar, otherwise walk forward
        private void SignalStep(Setup s, int i)
        {
            int d = s.Dir;
            if (Failed(i, s.PbIdx, d))
            {
                Triggered(s, i);
                return;
            }
            // not triggered: this bar becomes the new signal bar (walk forward),
            // whether it pushed further (new low/high) or was an inside bar
            bool pushed = PullbackBar(i, d);
            s.PbIdx = i;
            DrawLabel(s, "2", i);
            signal[CurrentBar - i] = d;
            if (pushed && AlertOnFl2 && AlertOnWalk)
                FireAlert(s, i, "walked forward");
        }

        private Setup Detach(Setup s)
        {
            return new Setup
            {
                Dir = s.Dir, Phase = s.Phase, Id = s.Id, ExtIdx = s.ExtIdx, ExtPrice = s.ExtPrice,
                Crossed = s.Crossed, PbIdx = s.PbIdx, MicroTags = s.MicroTags, Fl1TrigIdx = s.Fl1TrigIdx, LastAlertBar = s.LastAlertBar,
                HasMicroFl1 = s.HasMicroFl1, HasMicroFl2 = s.HasMicroFl2, Fl1LabelIdx = s.Fl1LabelIdx, Fl2LabelIdx = s.Fl2LabelIdx
            };
        }

        // a detached live fL2 only walks / triggers; it is dropped once triggered or if price
        // goes beyond its extreme
        private void StepDetached(Setup t, int i)
        {
            CheckLiveMicro(t, i);
            if (Beyond(PbSide(i, t.Dir), t.ExtPrice, t.Dir))
            {
                t.Phase = Idle;
                HandleFailedSetup(t);   // detached live fL2 invalidated without ever triggering
                return;
            }
            SignalStep(t, i);
        }

        private void ProcessDetached(int i)
        {
            for (int k = detached.Count - 1; k >= 0; k--)
            {
                Setup t = detached[k];
                if ((t.Dir > 0 && !ShowBull) || (t.Dir < 0 && !ShowBear))
                    continue;
                StepDetached(t, i);
                if (t.Phase != Signal2)
                    detached.RemoveAt(k);
            }
        }

        private void Start(Setup s, int i)
        {
            s.Id       = ++setupCounter;
            s.ExtIdx   = i;
            s.ExtPrice = PbSide(i, s.Dir);
            s.Crossed  = ClosedBeyondEma(i, s.Dir);
            s.Phase    = SeekPb;
            s.HasMicroFl1 = false;     // fresh cycle -- don't carry over the previous setup's label state
            s.HasMicroFl2 = false;
            s.Fl1LabelIdx = -1;
            s.Fl2LabelIdx = -1;
            if (s.Crossed)
                DrawBreakout(s, i);
        }

        // line from the extreme to the close of the bar that broke out through the EMA
        private void DrawBreakout(Setup s, int i)
        {
            if (!ShowBreakoutLine)
                return;
            Draw.Line(this, "EFL2_bo_" + s.Id, false,
                      CurrentBar - s.ExtIdx, s.ExtPrice,
                      CurrentBar - i, Close.GetValueAt(i),
                      s.Dir > 0 ? BullLineBrush : BearLineBrush,
                      DashStyleHelper.Solid, BreakoutLineWidth);
        }

        // the forming bar has just traded through the previous bar -> alert immediately
        private void CheckIntrabar(Setup s, int c)
        {
            if (!AlertOnFl2)
                return;

            int d = s.Dir;

            // outside bar forming: completes the fL1 and trades through the previous bar
            if (s.Phase == Pb1 && s.Crossed && Failed(c, s.PbIdx, d) && PullbackBar(c, d)
                && (c - 1 > s.PbIdx || !PullbackFirst(c, d))
                && !Beyond(PbSide(c, d), s.ExtPrice, d))
            {
                FireAlert(s, c, "set up");
                return;
            }

            bool waiting = (s.Phase == SeekL2 && s.Crossed) || (s.Phase == Signal2 && AlertOnWalk);
            if (!waiting)
                return;

            if (s.Phase == SeekL2 && MaxSetupBars > 0 && c - s.ExtIdx > MaxSetupBars)
                return;
            if (Beyond(PbSide(c, d), s.ExtPrice, d))
                return;
            if (s.Phase == Signal2 && Failed(c, s.PbIdx, d))
                return;

            if (PullbackBar(c, d))
                FireAlert(s, c, s.Phase == Signal2 ? "walked forward" : "set up");
        }

        // ---------- helpers (d = +1 bull, -1 bear) ----------

        private bool IsActive(Setup s)
        {
            return s.Phase == SeekPb || s.Phase == Pb1 || s.Phase == SeekL2 || s.Phase == Signal2;
        }

        // the side of the bar that the pullback pushes: low for bull, high for bear
        private double PbSide(int i, int d)  { return d > 0 ? Low.GetValueAt(i)  : High.GetValueAt(i); }
        // the other side: high for bull, low for bear
        private double OppSide(int i, int d) { return d > 0 ? High.GetValueAt(i) : Low.GetValueAt(i); }

        // a is further in the pullback direction than b (lower for bull, higher for bear)
        private bool Beyond(double a, double b, int d)
        {
            return d > 0 ? a < b - eps : a > b + eps;
        }

        // bar i trades below the previous bar's low (bull) / above its high (bear)
        private bool PullbackBar(int i, int d)
        {
            return Beyond(PbSide(i, d), PbSide(i - 1, d), d);
        }

        // bar i trades above the high of bar j (bull) / below its low (bear)
        private bool Failed(int i, int j, int d)
        {
            return Beyond(OppSide(j, d), OppSide(i, d), d);
        }

        private bool IsExtreme(int i, int d)
        {
            double p = PbSide(i, d);
            double e = ema.Value.GetValueAt(i);
            if (d > 0 ? p >= e : p <= e)
                return false;                       // extreme must be beyond the EMA

            for (int k = 1; k < ExtremeLookback; k++)
                if (Beyond(PbSide(i - k, d), p, d))
                    return false;
            return true;
        }

        private bool ClosedBeyondEma(int i, int d)
        {
            double c = Close.GetValueAt(i);
            double e = ema.Value.GetValueAt(i);
            double m = BreakoutCloseAbr > 0 ? BreakoutCloseAbr * AvgBarRange(i) : 0;
            return d > 0 ? c > e + m + eps * 0.01 : c < e - m - eps * 0.01;
        }

        // Countertrend-to-EMA200 gate (ported from the project's web backtest,
        // lib/emaFailedL2.mjs DEFAULT_EFL2_BRACKET.trendFilterOn / route.ts /
        // boot.ts, 2026-12-05/06 research). A setup is countertrend when its
        // direction opposes the TrendEmaPeriod EMA's slope over the last
        // TrendSlopeLookback bars: long only when the EMA is falling, short only
        // when it's rising. signalIdx must be the FINAL signal bar at the moment
        // of trigger (s.PbIdx read from Triggered(), not frozen earlier -- the
        // signal bar can walk forward before it triggers). Insufficient history
        // (signalIdx < TrendSlopeLookback) is treated as NOT countertrend
        // (excluded), matching the backtest's slope=0 fallback.
        private bool IsCountertrend(int d, int signalIdx)
        {
            if (signalIdx < TrendSlopeLookback)
                return false;
            double slope = emaTrend.Value.GetValueAt(signalIdx) - emaTrend.Value.GetValueAt(signalIdx - TrendSlopeLookback);
            return d > 0 ? slope < 0 : slope > 0;
        }

        // average high-low range of the AbrPeriod bars before bar i (bar i itself excluded,
        // so a big breakout bar does not raise its own threshold)
        private double AvgBarRange(int i)
        {
            int n = Math.Min(AbrPeriod, i);
            if (n <= 0)
                return 0;
            double sum = 0;
            for (int k = 1; k <= n; k++)
                sum += High.GetValueAt(i - k) - Low.GetValueAt(i - k);
            return sum / n;
        }

        private Brush Faded(Brush b)
        {
            Brush c = (b ?? Brushes.Gold).Clone();
            c.Opacity = StripeOpacity / 100.0;
            c.Freeze();
            return c;
        }

        private string Fl2Name(int d) { return d > 0 ? "fL2" : "fH2"; }

        // textBrushOverride: used by HandleFailedSetup to recolor an existing
        // label yellow (failed setup that has a micro DB/DT) by redrawing it
        // at its already-recorded index -- same draw tag, so it replaces the
        // old-colored label in place rather than adding a second one.
        private void DrawLabel(Setup s, string n, int idx, Brush textBrushOverride = null)
        {
            if (n == "1") s.Fl1LabelIdx = idx; else s.Fl2LabelIdx = idx;

            // A resolved scalp outcome (see ResolveTrade) always wins over any
            // other override -- the two are mutually exclusive in practice (a
            // setup that fails before Triggered() never gets a tradeOutcome
            // entry, and a triggered setup's Phase is Done so HandleFailedSetup
            // never fires for it). Colors the label's BACKGROUND, not its text.
            Brush outcome = null;
            bool  hasOutcome = n == "2" && tradeOutcome.TryGetValue(s.Id, out outcome);

            if (ArrowOnlyMode)
            {
                // No text labels at all in this mode -- f1 isn't the tradeable
                // signal, so it gets nothing; f2 gets a plain arrow under (bull)
                // or over (bear) the SB instead of the "fL2"/"fH2" text box.
                RemoveDrawObject("EFL2_" + (s.Dir > 0 ? "fL1" : "fH1") + "_" + s.Id);
                RemoveDrawObject("EFL2_" + (s.Dir > 0 ? "fL2" : "fH2") + "_" + s.Id);
                if (n == "2")
                {
                    // No arrow at all until the trade actually resolves -- a
                    // pending/still-open trigger (walk-forward pre-resolution,
                    // or the gap between Triggered() and ResolveTrade) shows
                    // nothing, not a "pending" black arrow.
                    if (hasOutcome)
                    {
                        // Draw.ArrowUp/ArrowDown have no size parameter at all --
                        // confirmed via .NET reflection on the installed NT8
                        // assemblies, and this project already hit the same wall
                        // in DtDbScannerV3.cs: triangle/font-glyph/custom
                        // Draw.Triangle markers were all tried and rejected
                        // because tick/bar-sized shapes "scale with zoom and bar
                        // width, so small at one zoom level became huge at
                        // another." Draw.Dot is their proven fix -- fixed small
                        // pixel size, zoom-stable, no parameter needed because
                        // it's already small. Direction is still conveyed by
                        // position (below the bar = bull, above = bear), same as
                        // the arrows were.
                        double pad = 3 * TickSize;
                        double y   = PbSide(idx, s.Dir) + (s.Dir > 0 ? -pad : pad);
                        Draw.Dot(this, "EFL2_arrow_" + s.Id, false, CurrentBar - idx, y, outcome);
                    }
                    else
                    {
                        RemoveDrawObject("EFL2_arrow_" + s.Id);
                    }
                }
                MarkMicro(s, n, idx);
                if (OnlyLastSetupLiveSession && !restoringSession)
                    TrackSessionSetup(s);
                return;
            }

            RemoveDrawObject("EFL2_arrow_" + s.Id);   // clean up a leftover arrow if the mode was just turned off
            string text    = (s.Dir > 0 ? "fL" : "fH") + n;
            Brush  bgBrush = n == "1" ? LabelFillBrush : Label2FillBrush;
            if (hasOutcome)
                bgBrush = outcome;

            Draw.Text(this, "EFL2_" + text + "_" + s.Id, false, text,
                      CurrentBar - idx, PbSide(idx, s.Dir),
                      s.Dir > 0 ? -LabelOffset : LabelOffset,
                      textBrushOverride ?? LabelTextBrush, labelFont, TextAlignment.Center,
                      LabelOutlineBrush, bgBrush, LabelFillOpacity);
            MarkMicro(s, n, idx);
            if (OnlyLastSetupLiveSession && !restoringSession)
                TrackSessionSetup(s);
        }

        // Live version of the micro DB/DT check: called once per closed bar while
        // a setup is actively searching for its next label (SeekPb/Pb1 before fL1,
        // SeekL2/Signal2 before fL2). Checks only the ONE pair that just became
        // confirmable (right-neighbour bar i just closed), so the box + "(fL1)"/
        // "(fL2)" marker appears the moment it forms -- the earliest point it can
        // possibly be known -- instead of waiting for the real fL1/fL2 label to
        // fire later and finding it only retroactively (which also classified
        // it wrong whenever fL1 had already confirmed by the time MarkMicro's old
        // bulk rescan ran: everything in that one backward sweep got stamped with
        // whichever single "n" the caller passed, even a pair that actually formed
        // after the phase had already moved on to searching for fL2). Here the
        // label is whichever phase is ACTUALLY active bar by bar, so that can't
        // happen. MarkMicro (below, still called from DrawLabel at the real label
        // and at session-restore) is unchanged -- it re-finds/redraws the same
        // pairs from the same bar data, which is harmless and idempotent, and is
        // what restores a hidden setup's micro boxes after HideSetup removed them.
        private void CheckLiveMicro(Setup s, int i)
        {
            if (!ShowMicro)
                return;
            bool seekingFl1 = ShowFl1 && (s.Phase == SeekPb || s.Phase == Pb1);   // f2-only view: no (fL1) micro marks either
            bool seekingFl2 = s.Phase == SeekL2 || s.Phase == Signal2;
            if (!seekingFl1 && !seekingFl2)
                return;

            string n     = seekingFl1 ? "1" : "2";
            int    start = seekingFl1 ? s.ExtIdx : s.Fl1TrigIdx;
            int    d     = s.Dir;
            int    k     = i - 1;          // candidate pair = bars (k-1, k); right neighbour = i
            if (k - 2 < start || k - 2 < 0)
                return;

            double tol = MicroTolTicks * TickSize + eps * 0.01;
            double a = PbSide(k - 1, d), b = PbSide(k, d);
            if (Math.Abs(a - b) > tol)
                return;
            double p = d > 0 ? Math.Min(a, b) : Math.Max(a, b);
            if (!Beyond(PbSide(k - 2, d), p, d))                               // left: lower low / higher high
                return;
            if (Beyond(PbSide(i, d), p - d * MicroTolTicks * TickSize, d))      // right (bar i): equal or higher / lower
                return;

            string prefix = "EFL2_mic_" + (d > 0 ? "B" : "T") + "_" + s.Id + "_" + n + "_";
            string tag    = prefix + k;
            if (s.MicroTags == null)
                s.MicroTags = new System.Collections.Generic.List<string>();
            if (s.MicroTags.Contains(tag))
                return;                    // already marked (defensive -- shouldn't happen)

            s.MicroTags.Add(tag);
            if (n == "1") s.HasMicroFl1 = true; else s.HasMicroFl2 = true;
            Draw.Rectangle(this, tag + "_box", false,
                           CurrentBar - (k - 2), p,
                           CurrentBar - i, p + d * MicroBoxTicks * TickSize,
                           Brushes.Transparent, MicroFillBrush, MicroOpacity);
            if (ShowMicroLabel)
                Draw.Text(this, tag, false, "(" + (d > 0 ? "fL" : "fH") + n + ")",
                          CurrentBar - k, p, d > 0 ? -MicroLabelOffset : MicroLabelOffset,
                          MicroTextBrush, labelFont, TextAlignment.Center,
                          Brushes.Goldenrod, MicroFillBrush, 100);

            // Also run its own scalp simulation (logged under "mDB"/"mDT" in the
            // trade tile) -- synthetic negative id so it can never collide with
            // (or accidentally recolor) a real fL2/fH2 setup's label.
            OpenTradeFrom(k, d, d > 0 ? "mDB" : "mDT", --microTradeCounter, null, s.Id, n, p);
        }

        // micro double bottom / top before the fL1/fL2 bar idx: two adjacent bars with the same low
        // (bull) / high (bear); the bar left of them has a lower low (higher high), the bar right of
        // them an equal or higher low (equal or lower high). All such pairs are marked.
        // Redrawn on every call, so the marks move or disappear when the fL2 walks forward.
        private void MarkMicro(Setup s, string n, int idx)
        {
            // Reset BEFORE the ShowMicro early-return and BEFORE the rescan below,
            // so this always reflects "is there a micro box at the position just
            // drawn" fresh each call -- never a stale true from an earlier walk
            // step, and correctly false if the user has ShowMicro turned off.
            if (n == "1") s.HasMicroFl1 = false; else s.HasMicroFl2 = false;
            if (!ShowMicro)
                return;
            int    d      = s.Dir;
            string prefix = "EFL2_mic_" + (d > 0 ? "B" : "T") + "_" + s.Id + "_" + n + "_";

            if (s.MicroTags == null)
                s.MicroTags = new System.Collections.Generic.List<string>();
            for (int t = s.MicroTags.Count - 1; t >= 0; t--)
                if (s.MicroTags[t].StartsWith(prefix))
                {
                    RemoveDrawObject(s.MicroTags[t]);
                    RemoveDrawObject(s.MicroTags[t] + "_box");
                    s.MicroTags.RemoveAt(t);
                }

            int    start = n == "1" ? s.ExtIdx : s.Fl1TrigIdx;   // left neighbour may be the extreme bar itself
            double tol   = MicroTolTicks * TickSize + eps * 0.01;

            for (int k = idx - 1; k - 2 >= start && k - 2 >= 0; k--)   // pair = bars k-1, k ; right neighbour k+1 <= idx
            {
                double a = PbSide(k - 1, d), b = PbSide(k, d);
                if (Math.Abs(a - b) > tol)
                    continue;
                double p = d > 0 ? Math.Min(a, b) : Math.Max(a, b);
                if (!Beyond(PbSide(k - 2, d), p, d))                  // left: lower low / higher high
                    continue;
                if (Beyond(PbSide(k + 1, d), p - d * MicroTolTicks * TickSize, d))   // right: equal or higher / lower
                    continue;

                string tag = prefix + k;
                s.MicroTags.Add(tag);
                if (n == "1") s.HasMicroFl1 = true; else s.HasMicroFl2 = true;

                // A resolved win/loss (RecolorMicro) always wins over the plain
                // MicroFillBrush -- otherwise this bulk rescan (real label
                // confirm, session-restore) would clobber the outcome color
                // back to yellow the next time it redraws this same tag.
                Brush boxBrush;
                if (!microOutcome.TryGetValue(tag, out boxBrush))
                    boxBrush = MicroFillBrush;

                Draw.Rectangle(this, tag + "_box", false,
                               CurrentBar - (k - 2), p,                // one bar left of the pair
                               CurrentBar - (k + 1), p + d * MicroBoxTicks * TickSize,   // one bar right of the pair
                               Brushes.Transparent, boxBrush, MicroOpacity);
                // Labeled by WHICH search found it (n = "1" between the extreme
                // and fL1, "2" between fL1 and fL2) using the same fL/fH + n
                // naming as the real labels, in parens -- e.g. "(fH2)" -- since
                // this micro DB/DT pair IS being counted/read as that signal,
                // not just decoration. The real fL1/fL2 (or fH1/fH2) label
                // still gets placed separately wherever the normal walk-forward
                // logic ends up (unchanged) -- this is a second, earlier marker
                // at the micro-pattern location, not a replacement for it.
                if (ShowMicroLabel)
                    Draw.Text(this, tag, false, "(" + (d > 0 ? "fL" : "fH") + n + ")",
                              CurrentBar - k, p, d > 0 ? -MicroLabelOffset : MicroLabelOffset,
                              MicroTextBrush, labelFont, TextAlignment.Center,
                              Brushes.Goldenrod, boxBrush, 100);
            }
        }

        private void FireAlert(Setup s, int idx, string what)
        {
            if (State != State.Realtime || s.LastAlertBar == idx)
                return;
            s.LastAlertBar = idx;
            Alert("EFL2_" + s.Dir + "_" + idx, Priority.High,
                  string.Format("{0} {1} {2} @ {3}", Instrument.MasterInstrument.Name, Fl2Name(s.Dir), what,
                                Instrument.MasterInstrument.FormatPrice(Close[0])),
                  soundPath, 0, Brushes.Black, s.Dir > 0 ? Brushes.LimeGreen : Brushes.Red);
        }

        #region Properties

        [Browsable(false)]
        [XmlIgnore]
        public Series<double> Signal   // +1 on a bull fL2 bar, -1 on a bear fH2 bar, else 0
        {
            get { return signal; }
        }

        [NinjaScriptProperty]
        [Range(2, int.MaxValue)]
        [Display(Name = "Extreme lookback (bars)", Description = "The extreme must be the lowest low (bull) / highest high (bear) of this many bars, itself included", Order = 1, GroupName = "1. Setup")]
        public int ExtremeLookback { get; set; }

        [NinjaScriptProperty]
        [Range(1, int.MaxValue)]
        [Display(Name = "EMA period", Order = 2, GroupName = "1. Setup")]
        public int EmaPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(0, double.MaxValue)]
        [Display(Name = "Breakout close beyond EMA (x avg bar range)", Description = "The breakout bar must close this many average bar ranges beyond the EMA. 0 = any close on the other side", Order = 3, GroupName = "1. Setup")]
        public double BreakoutCloseAbr { get; set; }

        [NinjaScriptProperty]
        [Range(1, int.MaxValue)]
        [Display(Name = "Avg bar range period", Description = "Number of bars before the breakout bar used for the average bar range (high - low)", Order = 4, GroupName = "1. Setup")]
        public int AbrPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(0, int.MaxValue)]
        [Display(Name = "Max bars extreme to fL2", Description = "Drop the setup if no fL2 within this many bars of the extreme. 0 = off", Order = 5, GroupName = "1. Setup")]
        public int MaxSetupBars { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Bull setups (fL1 / fL2)", Order = 6, GroupName = "1. Setup")]
        public bool ShowBull { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Bear setups (fH1 / fH2)", Order = 7, GroupName = "1. Setup")]
        public bool ShowBear { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Show fL1 / fH1 labels", Order = 8, GroupName = "1. Setup")]
        public bool ShowFl1 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Alert on fL2 / fH2", Order = 1, GroupName = "2. Alerts")]
        public bool AlertOnFl2 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Alert again when walked forward", Order = 2, GroupName = "2. Alerts")]
        public bool AlertOnWalk { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Alert when price takes out the fL2 bar", Order = 3, GroupName = "2. Alerts")]
        public bool AlertOnTrigger { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Sound file", Description = "File in the NinjaTrader 8\\sounds folder", Order = 4, GroupName = "2. Alerts")]
        public string AlertSound { get; set; }

        [XmlIgnore]
        [Display(Name = "Label text", Order = 1, GroupName = "3. Labels")]
        public Brush LabelTextBrush { get; set; }

        [Browsable(false)]
        public string LabelTextBrushSerializable
        {
            get { return Serialize.BrushToString(LabelTextBrush); }
            set { LabelTextBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Label outline", Order = 2, GroupName = "3. Labels")]
        public Brush LabelOutlineBrush { get; set; }

        [Browsable(false)]
        public string LabelOutlineBrushSerializable
        {
            get { return Serialize.BrushToString(LabelOutlineBrush); }
            set { LabelOutlineBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "fL1 / fH1 background", Order = 3, GroupName = "3. Labels")]
        public Brush LabelFillBrush { get; set; }

        [Browsable(false)]
        public string LabelFillBrushSerializable
        {
            get { return Serialize.BrushToString(LabelFillBrush); }
            set { LabelFillBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "fL2 / fH2 background", Order = 4, GroupName = "3. Labels")]
        public Brush Label2FillBrush { get; set; }

        [Browsable(false)]
        public string Label2FillBrushSerializable
        {
            get { return Serialize.BrushToString(Label2FillBrush); }
            set { Label2FillBrush = Serialize.StringToBrush(value); }
        }

        [Range(0, 100)]
        [Display(Name = "Background opacity (%)", Order = 5, GroupName = "3. Labels")]
        public int LabelFillOpacity { get; set; }

        [Range(6, 40)]
        [Display(Name = "Label font size", Order = 6, GroupName = "3. Labels")]
        public int LabelFontSize { get; set; }

        [Range(0, 200)]
        [Display(Name = "Label offset (pixels)", Order = 7, GroupName = "3. Labels")]
        public int LabelOffset { get; set; }

        [Display(Name = "Show breakout line", Description = "Line from the extreme to the close of the bar that broke out through the EMA", Order = 1, GroupName = "4. Breakout line")]
        public bool ShowBreakoutLine { get; set; }

        [XmlIgnore]
        [Display(Name = "Bull line", Order = 2, GroupName = "4. Breakout line")]
        public Brush BullLineBrush { get; set; }

        [Browsable(false)]
        public string BullLineBrushSerializable
        {
            get { return Serialize.BrushToString(BullLineBrush); }
            set { BullLineBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Bear line", Order = 3, GroupName = "4. Breakout line")]
        public Brush BearLineBrush { get; set; }

        [Browsable(false)]
        public string BearLineBrushSerializable
        {
            get { return Serialize.BrushToString(BearLineBrush); }
            set { BearLineBrush = Serialize.StringToBrush(value); }
        }

        [Range(1, 10)]
        [Display(Name = "Line width", Order = 4, GroupName = "4. Breakout line")]
        public int BreakoutLineWidth { get; set; }

        [Display(Name = "Show micro DB / DT", Description = "Box + label (mDB / mDT) for two adjacent bars with the same low (high) before an fL1/fL2 (fH1/fH2); lower low (higher high) to their left, equal or higher low (equal or lower high) to their right", Order = 1, GroupName = "6. Micro DB / DT")]
        public bool ShowMicro { get; set; }

        [Display(Name = "Show micro label", Description = "Off = box only. On = \"(fL1)\"/\"(fH1)\" or \"(fL2)\"/\"(fH2)\" in parens at the micro DB/DT pair -- it's counted/read as that signal, an earlier marker alongside (not instead of) the real label placed later by the normal walk-forward logic.", Order = 8, GroupName = "6. Micro DB / DT")]
        public bool ShowMicroLabel { get; set; }

        [Range(0, 5)]
        [Display(Name = "Tolerance (ticks)", Description = "0 = the two lows (highs) must be exactly equal", Order = 2, GroupName = "6. Micro DB / DT")]
        public int MicroTolTicks { get; set; }

        [Range(1, 40)]
        [Display(Name = "Box height (ticks)", Order = 3, GroupName = "6. Micro DB / DT")]
        public int MicroBoxTicks { get; set; }

        [XmlIgnore]
        [Display(Name = "Box / label fill", Order = 4, GroupName = "6. Micro DB / DT")]
        public Brush MicroFillBrush { get; set; }

        [Browsable(false)]
        public string MicroFillBrushSerializable
        {
            get { return Serialize.BrushToString(MicroFillBrush); }
            set { MicroFillBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Label text", Order = 5, GroupName = "6. Micro DB / DT")]
        public Brush MicroTextBrush { get; set; }

        [Browsable(false)]
        public string MicroTextBrushSerializable
        {
            get { return Serialize.BrushToString(MicroTextBrush); }
            set { MicroTextBrush = Serialize.StringToBrush(value); }
        }

        [Range(1, 100)]
        [Display(Name = "Box opacity (%)", Order = 6, GroupName = "6. Micro DB / DT")]
        public int MicroOpacity { get; set; }

        [Range(0, 200)]
        [Display(Name = "Label offset (pixels)", Order = 7, GroupName = "6. Micro DB / DT")]
        public int MicroLabelOffset { get; set; }

        [Display(Name = "Show outside-bar stripe", Description = "Stripe through outside fL2/fH2 bars where the break-order rule (live tick order / IBS) was applied", Order = 1, GroupName = "5. Outside-bar stripe")]
        public bool ShowOutsideStripe { get; set; }

        [XmlIgnore]
        [Display(Name = "Failed inside the bar", Description = "Pullback side broke first: fL2/fH2 failed inside this bar, or (on the fL1 bar's outside bar) only a deeper first pullback", Order = 2, GroupName = "5. Outside-bar stripe")]
        public Brush StripeDoneBrush { get; set; }

        [Browsable(false)]
        public string StripeDoneBrushSerializable
        {
            get { return Serialize.BrushToString(StripeDoneBrush); }
            set { StripeDoneBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Signal stays live", Description = "Other side broke first: the bar is the live fL2/fH2 signal bar", Order = 3, GroupName = "5. Outside-bar stripe")]
        public Brush StripeLiveBrush { get; set; }

        [Browsable(false)]
        public string StripeLiveBrushSerializable
        {
            get { return Serialize.BrushToString(StripeLiveBrush); }
            set { StripeLiveBrush = Serialize.StringToBrush(value); }
        }

        [Range(1, 30)]
        [Display(Name = "Stripe width", Order = 4, GroupName = "5. Outside-bar stripe")]
        public int StripeWidth { get; set; }

        [Range(1, 100)]
        [Display(Name = "Stripe opacity (%)", Order = 5, GroupName = "5. Outside-bar stripe")]
        public int StripeOpacity { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Enable countertrend filter", Description = "Only alert on fL2/fH2 triggers that are countertrend to the Trend EMA (validated web-backtest research, 2026-12-05/06): long only kept when the Trend EMA is falling, short only when it's rising. OFF by default, same convention as every filter in this project. Does NOT affect setup detection or the fL1/fL2 labels/'set up'/'walked forward' alerts -- only the final trigger alert and the CT/WT marker.", Order = 1, GroupName = "7. Trend filter")]
        public bool TrendFilterOn { get; set; }

        [NinjaScriptProperty]
        [Range(2, int.MaxValue)]
        [Display(Name = "Trend EMA period", Order = 2, GroupName = "7. Trend filter")]
        public int TrendEmaPeriod { get; set; }

        [NinjaScriptProperty]
        [Range(1, int.MaxValue)]
        [Display(Name = "Trend slope lookback (bars)", Description = "Slope = TrendEMA[signal bar] - TrendEMA[signal bar - this many bars]", Order = 3, GroupName = "7. Trend filter")]
        public int TrendSlopeLookback { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Show CT / WT marker at trigger", Description = "Only drawn when the countertrend filter is on", Order = 4, GroupName = "7. Trend filter")]
        public bool ShowTrendMarker { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Clean failed/invalidated setup labels", Description = "When a setup is invalidated (price beyond its extreme), times out (MaxSetupBars), or ends via a second pullback before any EMA breakout -- i.e. it never reached step 6 (triggered) -- its fL1/fH1 or fL2/fH2 label is removed. EXCEPTION: if that label currently has a micro DB/DT box, the label is recolored (see the color below) instead of removed -- the micro pattern on a failed setup is itself worth flagging, not hiding. OFF by default.", Order = 1, GroupName = "8. Failed-setup labels")]
        public bool CleanFailedLabels { get; set; }

        [XmlIgnore]
        [Display(Name = "Failed-with-micro label color", Order = 2, GroupName = "8. Failed-setup labels")]
        public Brush FailedMicroLabelBrush { get; set; }

        [Browsable(false)]
        public string FailedMicroLabelBrushSerializable
        {
            get { return Serialize.BrushToString(FailedMicroLabelBrush); }
            set { FailedMicroLabelBrush = Serialize.StringToBrush(value); }
        }

        [NinjaScriptProperty]
        [Display(Name = "Only show last N setups (this session)", Description = "Chart-declutter only: hides every earlier setup's labels/micro boxes/breakout line in whichever session is still forming (today's live session), keeping just the N most recent visible (N = the count below). The moment that session ends, everything hidden during it is redrawn -- a closed/prior session always ends up showing every setup it had. Does not affect alerts or setup detection.", Order = 1, GroupName = "9. Live-session declutter")]
        public bool OnlyLastSetupLiveSession { get; set; }

        [NinjaScriptProperty]
        [Range(1, 20)]
        [Display(Name = "Visible setups (this session)", Description = "How many of the most recent setups stay visible in the still-forming session when the toggle above is on", Order = 2, GroupName = "9. Live-session declutter")]
        public int VisibleSetupsThisSession { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Show session W/L stats tile", Description = "Running count of 4t-scalp wins/losses, win rate, and $ for the current session (resets each new session)", Order = 1, GroupName = "10. Session stats")]
        public bool ShowSessionStatsTile { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Stats tile position", Order = 2, GroupName = "10. Session stats")]
        public TextPosition StatsTilePosition { get; set; }

        [NinjaScriptProperty]
        [Range(8, 36)]
        [Display(Name = "Stats tile font size", Description = "Consolas (monospace, for column alignment)", Order = 3, GroupName = "10. Session stats")]
        public int StatsTileFontSize { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Scalp size mode", Description = "FixedTicks = the tick count below. AbrMultiple = ScalpAbrMultiple x the average High-Low range of the AbrPeriod bars before the SB (same ABR already used by BreakoutCloseAbr -- \"ABR(8)\" with the default AbrPeriod=8), rounded to the nearest tick, min 1.", Order = 4, GroupName = "10. Session stats")]
        public ScalpSizeMode ScalpMode { get; set; }

        [NinjaScriptProperty]
        [Range(1, 50)]
        [Display(Name = "Scalp size (ticks)", Description = "Target distance beyond entry when Scalp size mode = FixedTicks. Fill always requires 1t through on entry/stop/target (this project's fill-realism convention, always on -- not a toggle).", Order = 5, GroupName = "10. Session stats")]
        public int ScalpTicks { get; set; }

        [NinjaScriptProperty]
        [Range(0.1, 10.0)]
        [Display(Name = "Scalp size (x ABR)", Description = "Target distance beyond entry when Scalp size mode = AbrMultiple, as a multiple of the AbrPeriod-bar average range", Order = 6, GroupName = "10. Session stats")]
        public double ScalpAbrMultiple { get; set; }

        [NinjaScriptProperty]
        [Range(1, 50)]
        [Display(Name = "Max sessions shown (separate tiles)", Description = "One tile per session, one per screen corner. Actually capped at 4 in code (NT8's Draw.TextFixed only has 4 corners) -- Range stays wide here so a chart/template saved with an older value doesn't fail to load. Older sessions beyond 4 stay fully logged in memory, just not displayed.", Order = 7, GroupName = "10. Session stats")]
        public int MaxSessionsInTile { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "RTH template name", Description = "NT8 Trading Hours template used to classify each trade RTH vs ETH (begin/end + holidays/half-days handled by NT8, not hand-rolled here)", Order = 8, GroupName = "10. Session stats")]
        public string RthTemplateName { get; set; }

        [XmlIgnore]
        [Display(Name = "Win background", Order = 9, GroupName = "10. Session stats")]
        public Brush WinBrush { get; set; }

        [Browsable(false)]
        public string WinBrushSerializable
        {
            get { return Serialize.BrushToString(WinBrush); }
            set { WinBrush = Serialize.StringToBrush(value); }
        }

        [XmlIgnore]
        [Display(Name = "Loss background", Order = 10, GroupName = "10. Session stats")]
        public Brush LossBrush { get; set; }

        [Browsable(false)]
        public string LossBrushSerializable
        {
            get { return Serialize.BrushToString(LossBrush); }
            set { LossBrush = Serialize.StringToBrush(value); }
        }

        [NinjaScriptProperty]
        [Display(Name = "Arrow-only mode (no text labels)", Description = "Removes every fL1/fH1/fL2/fH2 text label. f1 shows nothing (it isn't the tradeable signal); f2 shows a plain arrow under (bull) / over (bear) the SB instead, colored by win/loss once resolved.", Order = 1, GroupName = "11. Display mode")]
        public bool ArrowOnlyMode { get; set; }

        [NinjaScriptProperty]
        [Range(0.1, 10.0)]
        [Display(Name = "Stop size when SB is an outside bar (x ABR)", Description = "When the anchor bar (SB) is itself an outside bar relative to the bar before it, its own range is an outlier, not a real structural stop reference -- the stop offset becomes this multiple of the AbrPeriod-bar average range instead of the usual 1t. Normal (non-outside-bar) anchors are unaffected.", Order = 1, GroupName = "12. Outside-bar stop")]
        public double StopAbrMultiple { get; set; }

        #endregion
    }
}
