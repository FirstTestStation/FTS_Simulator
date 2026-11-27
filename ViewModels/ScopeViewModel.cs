using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using FTS_Simulator.MVVM;
using SimulatorApp;

namespace FTS_Simulator.ViewModels
{
    /// <summary>One "Label: Value" pair of the settings read-out; the view colours label and value differently.</summary>
    public sealed class ScopeField
    {
        public ScopeField(string label, string value) { Label = label; Value = value; }
        public string Label { get; }
        public string Value { get; }
    }

    public class ScopeChannel : ViewModelBase
    {
        public string Name { get; set; } = "CH1";

        // Channel id as it appears in the XML: "CH1" (Tektronix: CH1:SCA? / SEL:CH1?) or "CHAN1"
        // (Keysight: CHAN1:SCAL? / CHAN1:DISP?). Name is always the short "CH1" form.
        public string Id { get; set; } = "CH1";

        public Brush TraceColor { get; set; } = Brushes.Yellow;

        private bool _enabled = true;
        public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }

        // The virtual "probe cable": null = nothing physically connected to this
        // input, same as an open BNC on a real scope. Set via ScopeViewModel.Connect
        // to point at any ILiveSignalSource — an AwgChannel draws its real waveform
        // (see UpdateTraces), any other source draws a flat line at its live Voltage.
        private ILiveSignalSource? _probe;
        public ILiveSignalSource? Probe { get => _probe; set => SetField(ref _probe, value); }

        // No fake waveform: a real scope has no SCPI command for "what signal is on
        // the probe" (that's physically wired in), so this simulator never invents one.
        // An enabled channel with no source draws a flat line at its offset — the same
        // thing a real scope shows on an open/unconnected input.

        private double _offset = 0; // Volts (converted from CH:POS, which is in divisions)
        public double Offset { get => _offset; set { if (SetField(ref _offset, value)) OnPropertyChanged(nameof(GroundMarkerTop)); } }

        private double _voltsPerDiv = 1.0;
        public double VoltsPerDiv { get => _voltsPerDiv; set { if (SetField(ref _voltsPerDiv, value)) OnPropertyChanged(nameof(GroundMarkerTop)); } }

        /// <summary>Top of the 0 V reference arrow on the left edge of the screen (the arrow is 8 px high, so -4 centres it on the ground level).</summary>
        public double GroundMarkerTop =>
            Math.Clamp(ScopeViewModel.PlotHeight / 2 - Offset / (VoltsPerDiv > 0 ? VoltsPerDiv : 1) * (ScopeViewModel.PlotHeight / ScopeViewModel.VerticalDivisions), 0, ScopeViewModel.PlotHeight) - 4;

        // Input settings shown on the channel card: CHn:COUP? and CHn:PRO? (Tektronix) / CHANn:PROB? (Keysight).
        private string _coupling = "—";
        public string Coupling { get => _coupling; set => SetField(ref _coupling, value); }

        /// <summary>Coupling as the signal path sees it: AC blocks the DC component, GND disconnects the input.</summary>
        public ScopeCoupling InputCoupling => _coupling switch
        {
            "AC" => ScopeCoupling.AC,
            "GND" => ScopeCoupling.GND,
            _ => ScopeCoupling.DC
        };

        // CHn:BAND? (Tektronix) / CHANn:BWL? (Keysight): bandwidth limit on/off.
        private bool _bandwidthLimited;
        public bool BandwidthLimited
        {
            get => _bandwidthLimited;
            set { if (SetField(ref _bandwidthLimited, value)) OnPropertyChanged(nameof(BandwidthText)); }
        }
        public string BandwidthText => _bandwidthLimited ? "Limit" : "Full";

        // CHn:INV? (Tektronix) / CHANn:INV? (Keysight): vertical inversion around the channel's ground.
        private bool _inverted;
        public bool Inverted
        {
            get => _inverted;
            set { if (SetField(ref _inverted, value)) OnPropertyChanged(nameof(InvertText)); }
        }
        public string InvertText => _inverted ? "On" : "Off";
        public double InvertSign => _inverted ? -1 : 1;

        private string _probeAttenuation = "—";
        public string ProbeAttenuation { get => _probeAttenuation; set => SetField(ref _probeAttenuation, value); }

        private static readonly PointCollection NoPoints = CreateEmptyFrozen();
        private static PointCollection CreateEmptyFrozen() { var p = new PointCollection(); p.Freeze(); return p; }

        private PointCollection _points = new();
        /// <summary>Trace shown on the screen. The real points are kept in _points while the FFT hides the trace,
        /// so the trace is back at once when the FFT goes off (even if the acquisition is stopped).</summary>
        public PointCollection Points { get => (_hiddenByFft || _hiddenByXy) ? NoPoints : _points; set => SetField(ref _points, value); }

        /// <summary>The channel's own trace, even while the FFT hides it on the screen (used by the Math trace).</summary>
        public PointCollection RawPoints => _points;

        private bool _hiddenByFft;
        /// <summary>True while the FFT is displayed with its source waveform off (Tektronix FFT:SRCWFM OFF).</summary>
        public bool HiddenByFft
        {
            get => _hiddenByFft;
            set { if (SetField(ref _hiddenByFft, value)) OnPropertyChanged(nameof(Points)); }
        }

        private bool _hiddenByXy;
        /// <summary>True while the display format is XY: the Y-T traces give way to the single XY trace.</summary>
        public bool HiddenByXy
        {
            get => _hiddenByXy;
            set { if (SetField(ref _hiddenByXy, value)) OnPropertyChanged(nameof(Points)); }
        }
    }

    public enum ScopeCoupling { DC, AC, GND }

    /// <summary>
    /// Fully SCPI-driven simulated oscilloscope. Channel enable, vertical scale/position,
    /// horizontal (timebase) scale and run/stop state all come from the loaded XML via
    /// InstSimulator — swapping the XML file supports a different scope, no code change.
    /// Channels are auto-detected from "CHn:" command prefixes. There is no synthetic
    /// waveform of its own: a real scope's SCPI has no command for "what signal is on
    /// the probe" (that's physically wired in). An enabled channel with nothing plugged
    /// in (Probe == null) traces a flat line, same as a real scope's open input. Call
    /// Connect() to simulate plugging an AwgChannel's output into a channel — the scope
    /// then draws that source's real signal through its own timebase/vertical scaling.
    /// </summary>
    /// <summary>A reference memory (REFA, REFB): drawn on the screen once saved (SAV:WAVE CHx,REFx) and switched on (SEL:REFx ON).</summary>
    public class ScopeRef : ViewModelBase
    {
        public string Id { get; set; } = "REFA";
        public Brush Color { get; set; } = Brushes.White;

        private bool _visible;
        /// <summary>Drawn on the screen: SEL:REFx is ON and a waveform has been saved in the memory.</summary>
        public bool Visible { get => _visible; set => SetField(ref _visible, value); }

        private bool _enabled;
        /// <summary>SEL:REFx state (ON / OFF), shown on the reference card.</summary>
        public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }

        private PointCollection _points = new();
        public PointCollection Points { get => _points; set => SetField(ref _points, value); }
    }

    public class ScopeViewModel : ViewModelBase
    {
        private readonly DispatcherTimer _timer;
        private readonly Random _rng = new();
        private readonly InstSimulator _sim;
        private double _tau;   // time shift (s) applied to every channel's waveform: the trigger alignment

        public string ModelName => _sim.ModelName;
        public string Port => _sim.DefaultPort ?? "";

        // Exposed so the same instrument's serial-side host can reuse this exact
        // instance instead of loading the XML into a second, diverging InstSimulator.
        public InstSimulator Simulator => _sim;

        public ObservableCollection<ScopeChannel> Channels { get; } = new();

        private double _timePerDiv = 0.001; // seconds/div (10 div across the screen)
        public double TimePerDiv
        {
            get => _timePerDiv;
            private set { if (SetField(ref _timePerDiv, value)) OnPropertyChanged(nameof(TimePerDivText)); }
        }
        /// <summary>Time base in engineering units, e.g. "2.5 ms/div", "500 ns/div".</summary>
        public string TimePerDivText => Eng(_timePerDiv, "s") + "/div";

        private bool _running = true;
        public bool Running { get => _running; private set => SetField(ref _running, value); }

        private string _runState = "RUN";
        /// <summary>Acquisition indicator shown on the screen: "RUN", "STOP" or "SINGLE" (armed, waiting for one trigger).</summary>
        public string RunState { get => _runState; private set => SetField(ref _runState, value); }

        private bool _singleSeq;
        /// <summary>True while the scope is in single-sequence mode (ACQ:STOPA SEQUENCE), whether armed or already stopped.</summary>
        public bool SingleSeq { get => _singleSeq; private set => SetField(ref _singleSeq, value); }

        // ---- Single-sequence acquisition (Tektronix ACQuire:STOPAfter SEQuence) ----
        // Like the real TBS: with STOPAfter = SEQuence, ACQ:STATE RUN arms ONE acquisition; once it has
        // completed (auto trigger, a real trigger event, or TRIG FORCe) the scope stops and ACQ:STATE?
        // answers 0. STOPAfter stays SEQuence until set back to RUNSTop; the next ACQ:STATE RUN re-arms.
        private volatile bool _seqArmed = true;     // an acquisition is running / armed
        private volatile bool _seqDone;             // the single sequence finished -> scope is stopped
        private volatile bool _forceTrig;           // TRIG FORCe received while armed
        private volatile bool _lastTriggered;       // set by ApplyTrigger
        private volatile bool _pendingForcedFrame;  // TRIG FORCe ended a single sequence: draw ONE fresh frame, then stay stopped
        private volatile bool _forcedStop;          // stopped by a forced trigger (State row shows "Forced" until the next ACQ:STATE)

        private static readonly Regex AcqStateCmdRegex = new Regex(@"^ACQ(?:UIRE)?:STAT(?:E)?\s+(\S+)\s*$", RegexOptions.Compiled);
        private static readonly Regex TrigForceRegex = new Regex(@"^TRIG(?:GER)?(?:[: ]MAIN)?[: ]FORC", RegexOptions.Compiled);   // TRIG FORCE, TRIG:FORCE, TRIG:MAIN FORCE

        /// <summary>Called for every incoming command (from InterceptScopeCommand); only observes, never answers.</summary>
        private void ObserveAcquisitionCommand(string upper)
        {
            if (upper == "*RST") { _seqArmed = true; _seqDone = false; _forceTrig = false; _pendingForcedFrame = false; _forcedStop = false; return; }

            var m = AcqStateCmdRegex.Match(upper);
            if (m.Success)
            {
                string v = m.Groups[1].Value;
                bool run = v == "RUN" || v == "ON" || (v != "STOP" && v != "OFF" && ParseD(v, 0) != 0);
                _seqDone = false; _forceTrig = false; _seqArmed = run; _pendingForcedFrame = false; _forcedStop = false;
                return;
            }

            if (TrigForceRegex.IsMatch(upper))
            {
                if (_seqArmed) _forceTrig = true;               // armed: the force ends the sequence (see SequenceStateProvider)
                else if (_seqDone) _pendingForcedFrame = true;  // single sequence already finished (e.g. AUTO completed at once): the force still captures one fresh frame
            }
        }

        private bool IsSingleSequence()
        {
            if (TryQueryFirst(new[] { "ACQ:STOPA?", "ACQuire:STOPAfter?" }, out var stopAfter)
                && stopAfter.Trim().ToUpperInvariant().StartsWith("SEQ", StringComparison.Ordinal))
                return true;
            return TryQueryFirst(new[] { "TRIG:SWE?", "TRIG:MAIN:MOD?" }, out var sweep)
                && sweep.Trim().ToUpperInvariant().StartsWith("SING", StringComparison.Ordinal);
        }

        private bool IsAutoTrigger()
        {
            TryQueryFirst(new[] { "TRIG:SWE?", "TRIG:MAIN:MOD?" }, out var mode);
            string m = (mode ?? "").Trim().ToUpperInvariant();
            return !(m.StartsWith("NORM", StringComparison.Ordinal) || m.StartsWith("SING", StringComparison.Ordinal));
        }

        /// <summary>Live override for ACQ:STATE? — answers 0 once a single sequence has completed,
        /// otherwise null (normal resolution: the value stored by ACQ:STATE RUN / STOP).</summary>
        private string? SequenceStateProvider()
        {
            if (!_seqDone && _seqArmed && IsSingleSequence()
                && (_forceTrig || _lastTriggered || IsAutoTrigger()))
            {
                // A forced trigger (not a real one) captures one frame at the moment it is received.
                if (_forceTrig && !_lastTriggered) _pendingForcedFrame = true;
                _forceTrig = false;
                _seqDone = true;
                _seqArmed = false;
            }
            return _seqDone ? "0" : null;
        }

        /// <summary>True once per TRIG FORCe: ending a single sequence, or forcing an acquisition while running.</summary>
        private bool ConsumeForcedFrame()
        {
            if (_pendingForcedFrame) { _pendingForcedFrame = false; return true; }
            if (_forceTrig && Running && !SingleSeq) { _forceTrig = false; return true; }
            return false;
        }

        private void UpdateRunState()
        {
            SingleSeq = IsSingleSequence();
            // SINGLE (amber) = armed in single-sequence mode and still waiting for its trigger; STOP once it has completed.
            RunState = !Running ? "STOP" : SingleSeq ? "SINGLE" : "RUN";
        }

        // ---- Zoom: only the zoomed window is displayed ------------------------------------------------------------
        // Tektronix: ZOOM:STATE ON, ZOOM:FACTOR X2|X5|X10 (zoom window = 1/factor of the record) and ZOOM:HORIZONTAL:POSITION
        // (centre of the zoom window, % of the record, 50 = middle). Keysight: TIM:MODE WIND with TIM:WIND:SCAL (s/div of the
        // delayed window) and TIM:WIND:POS (s). A real scope splits the screen (record on top, zoom below); here the whole
        // screen shows the zoomed window. Measurements, FFT and CURVE? still use the whole record, as on the instrument.
        private double _viewSpan;      // 0 = not zoomed
        private double _viewCenter;    // centre of the zoom window, seconds from the trigger point (screen centre of the record)

        /// <summary>Duration shown across the screen: the whole record (10 divisions) or the zoom window.</summary>
        private double ViewSpan => _viewSpan > 0 ? _viewSpan : TimePerDiv * 10;
        private double ViewCenter => _viewSpan > 0 ? _viewCenter : 0;
        /// <summary>Time, from the start of the record, of the left edge of the screen.</summary>
        private double ViewStart => TimePerDiv * 10 / 2 + ViewCenter - ViewSpan / 2;

        private void RefreshZoom()
        {
            double window = TimePerDiv * 10;
            double span = 0, center = 0;

            if (TryQuery("ZOOM:STATE?", out var zs))
            {
                if (IsOnText(zs) && TryQuery("ZOOM:FACTOR?", out var zf))
                {
                    double factor = ParseD(zf.Trim().TrimStart('X', 'x'), 1);
                    if (factor > 1)
                    {
                        span = window / factor;
                        center = (QueryD("ZOOM:HORIZONTAL:POSITION?", 50) / 100.0 - 0.5) * window;
                    }
                }
            }
            else if (TryQuery("TIM:MODE?", out var tm) && tm.StartsWith("WIND", StringComparison.OrdinalIgnoreCase))
            {
                double ws = QueryD("TIM:WIND:SCAL?", 0) * 10;
                if (ws > 0 && ws < window) { span = ws; center = QueryD("TIM:WIND:POS?", 0); }
            }

            if (span > 0)
                center = Math.Clamp(center, -window / 2 + span / 2, window / 2 - span / 2);   // the window stays inside the record
            _viewSpan = span;
            _viewCenter = center;
        }

        // ---- Display: DISPLAY:STYLE VECTORS | DOTS and DISPLAY:FORMAT YT | XY -----------------------------------
        // DOTS draws the traces as dots (see the TraceLine style in ScopeView.xaml). XY plots CH1 (horizontal) against
        // CH2 (vertical), each on its own volts/div and position, instead of the two Y-T traces.
        private bool _displayDots;
        public bool DisplayDots { get => _displayDots; private set => SetField(ref _displayDots, value); }

        private bool _displayXY;
        public bool DisplayXY { get => _displayXY; private set => SetField(ref _displayXY, value); }

        private string _displayText = "—";
        /// <summary>E.g. "Vectors  YT", "Dots  XY".</summary>
        public string DisplayText { get => _displayText; private set => SetField(ref _displayText, value); }

        private PointCollection _xyPoints = new();
        public PointCollection XyPoints { get => _xyPoints; private set => SetField(ref _xyPoints, value); }

        private bool _xyVisible;
        public bool XyVisible { get => _xyVisible; private set => SetField(ref _xyVisible, value); }

        public Brush XyColor { get; } = Brushes.Yellow;

        private void RefreshDisplay()
        {
            bool dots = TryQuery("DISPLAY:STYLE?", out var st)
                        && st.Trim().ToUpperInvariant().StartsWith("DOT", StringComparison.Ordinal);
            bool xy = TryQuery("DISPLAY:FORMAT?", out var fm)
                      && fm.Trim().ToUpperInvariant().StartsWith("XY", StringComparison.Ordinal);

            DisplayDots = dots;
            DisplayXY = xy;
            // DISPLAY:PERSIST? OFF (0) | 1 | 2 | 5 (seconds) | INF (99). Shown only: the persistence effect is not drawn.
            string persist = "";
            if (TryQuery("DISPLAY:PERSIST?", out var pr))
            {
                string pu = pr.Trim().ToUpperInvariant();
                double pn = ParseD(pu, double.NaN);
                persist = pu.StartsWith("OFF", StringComparison.Ordinal) || pn == 0 ? "Off"
                        : pu.StartsWith("INF", StringComparison.Ordinal) || pn >= 99 ? "Inf"
                        : double.IsNaN(pn) ? Title(pr.Trim())
                        : $"{pn:0.##} s";
            }

            DisplayText = _sim.HasQuery("DISPLAY:STYLE?") || _sim.HasQuery("DISPLAY:FORMAT?") || persist.Length > 0
                ? $"{(dots ? "Dots" : "Vectors")}  {(xy ? "XY" : "YT")}" + (persist.Length > 0 ? $"  Persist {persist}" : "")
                : "—";

            bool xyActive = xy && Channels.Count >= 2;           // CH1 = X, CH2 = Y
            foreach (var c in Channels) c.HiddenByXy = xyActive;
            XyVisible = xyActive;
            if (!xyActive && XyPoints.Count > 0) XyPoints = new PointCollection();
        }

        // XY trace from the two channel traces as drawn: horizontal = CH1 volts on CH1's scale (10 divisions across),
        // vertical = CH2 volts on CH2's scale (8 divisions), channel positions included.
        private void ComputeXyTrace()
        {
            if (!DisplayXY || Channels.Count < 2) return;
            var cx = Channels[0];
            var cy = Channels[1];
            double divWidth = PlotWidth / HorizontalDivisions;

            var pts = new PointCollection();
            for (int i = 0; i <= SampleCount; i++)
            {
                double x = PlotWidth * i / SampleCount;
                double vx = SignalVoltsAt(cx, x) + cx.Offset;
                double vy = SignalVoltsAt(cy, x) + cy.Offset;
                double px = Math.Clamp(PlotWidth / 2 + vx / (cx.VoltsPerDiv > 0 ? cx.VoltsPerDiv : 1) * divWidth, 0, PlotWidth);
                double py = Math.Clamp(PlotHeight / 2 - vy / (cy.VoltsPerDiv > 0 ? cy.VoltsPerDiv : 1) * DivisionHeight, 0, PlotHeight);
                pts.Add(new Point(px, py));
            }
            XyPoints = pts;
        }

        private bool _fault;
        public bool Fault
        {
            get => _fault;
            private set
            {
                if (!SetField(ref _fault, value)) return;
                // Force the immediate measurement to overrange while faulted, same
                // pattern used for the DMM's Fault -> MEAS?/VAL? override.
                _sim.OverrideQueryValue("MEASU:IMM:VAL?", value ? "9.9E+37" : null);
            }
        }

        public const double PlotWidth = 260;
        public const double PlotHeight = 120;
        public const int SampleCount = 300;

        // Graticule: 10 horizontal x 8 vertical divisions, as on the real scopes (see ScopeView.xaml).
        // One vertical division = DivisionHeight plot units; the ADC range in Acquire() is +/-4 divisions.
        public const int HorizontalDivisions = 10;
        public const int VerticalDivisions = 8;
        private const double DivisionHeight = PlotHeight / VerticalDivisions;

        // ---- Cursors drawn over the plot --------------------------------------------------------
        // Positions are in plot units (0..PlotWidth, 0..PlotHeight): bind them straight to Line.X1/X2/Y1/Y2.
        // X cursors are vertical lines (time), Y cursors horizontal lines (volts of the cursor source).
        private bool _cursorsVisible;
        public bool CursorsVisible { get => _cursorsVisible; private set => SetField(ref _cursorsVisible, value); }

        // Tektronix shows either the vertical bars (CURS:FUNC VBARS) or the horizontal ones (HBARS);
        // Keysight's manual mode shows both pairs.
        private bool _cursorXVisible = true, _cursorYVisible = true;
        public bool CursorXVisible { get => _cursorXVisible; private set => SetField(ref _cursorXVisible, value); }
        public bool CursorYVisible { get => _cursorYVisible; private set => SetField(ref _cursorYVisible, value); }

        private double _cursorX1Px, _cursorX2Px, _cursorY1Px, _cursorY2Px;
        public double CursorX1Px { get => _cursorX1Px; private set => SetField(ref _cursorX1Px, value); }
        public double CursorX2Px { get => _cursorX2Px; private set => SetField(ref _cursorX2Px, value); }
        public double CursorY1Px { get => _cursorY1Px; private set => SetField(ref _cursorY1Px, value); }
        public double CursorY2Px { get => _cursorY2Px; private set => SetField(ref _cursorY2Px, value); }

        private string _cursorReadout = "";
        /// <summary>Text shown next to the cursors, e.g. "ΔX 1 ms   1/ΔX 1 kHz   ΔY 4 V".</summary>
        public string CursorReadout { get => _cursorReadout; private set => SetField(ref _cursorReadout, value); }

        // ---- Trigger (edge): level marker, status and the triggered display ------------------------
        // The marker sits at TRIG level on the trigger source's own vertical scale (same mapping as its
        // trace, so it lines up with the crossing); "T" status text follows the real scope's wording.
        private bool _triggerVisible;
        public bool TriggerVisible { get => _triggerVisible; private set => SetField(ref _triggerVisible, value); }

        private double _triggerLevelPx, _triggerMarkerTop;
        public double TriggerLevelPx { get => _triggerLevelPx; private set => SetField(ref _triggerLevelPx, value); }
        /// <summary>Canvas.Top of the arrow head (level line minus half the arrow height).</summary>
        public double TriggerMarkerTop { get => _triggerMarkerTop; private set => SetField(ref _triggerMarkerTop, value); }

        private Brush _triggerBrush = Brushes.Orange;
        public Brush TriggerBrush { get => _triggerBrush; private set => SetField(ref _triggerBrush, value); }

        private string _triggerInfo = "";
        /// <summary>E.g. "Trig'd  CH1 ↗ 1.5 V", "Auto  CH1 ↘ 4 V" (level outside the signal), "Wait ...", "Stop ...".</summary>
        public string TriggerInfo { get => _triggerInfo; private set => SetField(ref _triggerInfo, value); }

        // ---- Settings shown under the screen (read from the XML state, both dialects) -----------------
        private string _horizontalPositionText = "—";
        /// <summary>Horizontal position: HOR:POS? (Tektronix) / TIM:POS? (Keysight), e.g. "0 s", "-2 ms".</summary>
        public string HorizontalPositionText { get => _horizontalPositionText; private set => SetField(ref _horizontalPositionText, value); }

        private IReadOnlyList<ScopeField> _triggerFields = Array.Empty<ScopeField>();
        /// <summary>Trigger settings as Label/Value pairs: Type, Src, Slope, Lvl, Mode, Cpl (coupling), Hold (holdoff).</summary>
        public IReadOnlyList<ScopeField> TriggerFields { get => _triggerFields; private set => SetField(ref _triggerFields, value); }

        private string _acquisitionText = "—";
        /// <summary>Sample / Average (16) / Peak detect / High res.</summary>
        public string AcquisitionText { get => _acquisitionText; private set => SetField(ref _acquisitionText, value); }

        private string _zoomText = "—";
        /// <summary>E.g. "Off", "On X5 (Position)", "On 500 µs/div".</summary>
        public string ZoomText { get => _zoomText; private set => SetField(ref _zoomText, value); }

        public RelayCommand InjectFaultCommand { get; }
        public RelayCommand ClearFaultCommand { get; }

        public ScopeViewModel(InstSimulator sharedSimulator, string xmlProfilePath)
        {
            _sim = sharedSimulator;
            _sim.CommandInterceptor = InterceptScopeCommand;   // waveform read-out / reference memories (see below)
            _sim.OverrideQueryProvider("ACQ:STATE?", SequenceStateProvider);   // single-sequence: back to 0 when done

            InjectFaultCommand = new RelayCommand(_ => Fault = true);
            ClearFaultCommand = new RelayCommand(_ => Fault = false);

            if (_sim.ModelName == "Unknown")
                _sim.LoadConfig(xmlProfilePath);

            BuildChannelsFromXml(xmlProfilePath);
            RefreshAll();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _timer.Tick += (_, _) => UpdateTraces();
            _timer.Start();
        }

        // Convenience overload for standalone use (no shared serial-side instance).
        public ScopeViewModel(string xmlProfilePath) : this(new InstSimulator(), xmlProfilePath) { }

        /// <summary>
        /// Simulates plugging a probe cable from any live signal source into this
        /// scope channel — an AwgChannel draws its real waveform (see UpdateTraces),
        /// any other ILiveSignalSource (PSU, eventually DAC/Digital IO...) draws a
        /// flat line at its live Voltage, same as a real scope on a DC-coupled input.
        /// Nothing is inferred automatically — like a real bench, two instruments
        /// sitting side by side don't affect each other until a cable actually links
        /// them. Pass null (or call Disconnect) to unplug.
        /// </summary>
        public void Connect(string scopeChannelId, ILiveSignalSource? source)
        {
            // DUT pins say "CH1" whatever the model's own prefix is (Keysight XML uses "CHAN1").
            var ch = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(scopeChannelId));
            if (ch != null) ch.Probe = source;
        }

        /// <summary>"CHAN1" (Keysight) and "CH1" (Tektronix) name the same channel.</summary>
        private static string Canon(string id) => id.Trim().ToUpperInvariant().Replace("CHAN", "CH");

        public void Disconnect(string scopeChannelId) => Connect(scopeChannelId, null);

        private void BuildChannelsFromXml(string xmlProfilePath)
        {
            var doc = XDocument.Load(xmlProfilePath);
            // CH1: (Tektronix) or CHAN1: (Keysight)
            var prefixRegex = new Regex(@"^(CH(?:AN)?\d+):", RegexOptions.IgnoreCase);

            var ids = doc.Descendants("Pair")
                .Select(p => (string?)p.Attribute("command"))
                .Where(c => c != null)
                .Select(c => prefixRegex.Match(c!))
                .Where(m => m.Success)
                .Select(m => m.Groups[1].Value.ToUpperInvariant())
                .Distinct()
                .OrderBy(p => p)
                .ToList();

            if (ids.Count == 0)
                ids.Add("CH1"); // always draw at least one trace

            var palette = new[] { Brushes.Yellow, Brushes.Cyan, Brushes.Magenta, Brushes.LimeGreen };

            for (int i = 0; i < ids.Count; i++)
            {
                Channels.Add(new ScopeChannel
                {
                    Name = Canon(ids[i]),
                    Id = ids[i],
                    TraceColor = palette[i % palette.Length]
                });
            }
        }

        private void RefreshAll()
        {
            // Both command dialects are understood; the XML decides which queries exist.
            //   Tektronix: HOR:SCA?  ACQ:STATE?  SEL:CHn?   CHn:SCA?    CHn:POS? (divisions)
            //   Keysight : TIM:SCAL? OPER:COND?  CHANn:DISP? CHANn:SCAL? CHANn:OFFS? (volts)
            if (TryQueryFirst(new[] { "HOR:SCA?", "TIM:SCAL?" }, out var hor)) TimePerDiv = ParseD(hor, TimePerDiv);
            if (TryQuery("ACQ:STATE?", out var acq)) Running = acq == "1";
            else if (TryQuery("OPER:COND?", out var cond)) Running = ((int)ParseD(cond, 8) & 8) != 0; // bit 3 = running

            foreach (var ch in Channels)
            {
                if (TryQueryFirst(new[] { $"SEL:{ch.Id}?", $"{ch.Id}:DISP?" }, out var sel)) ch.Enabled = sel == "1";
                if (TryQueryFirst(new[] { $"{ch.Id}:SCA?", $"{ch.Id}:SCAL?" }, out var sca))
                    ch.VoltsPerDiv = ParseD(sca, ch.VoltsPerDiv);

                // Tektronix CH:POS is in divisions: convert to volts for drawing.
                // Keysight CHAN:OFFS is already in volts.
                if (TryQuery($"{ch.Id}:POS?", out var pos))
                    ch.Offset = ParseD(pos, 0) * ch.VoltsPerDiv;
                else if (TryQuery($"{ch.Id}:OFFS?", out var offs))
                    ch.Offset = ParseD(offs, 0);
            }

            RefreshZoom();
            RefreshSettings();
            RefreshCursors();
            RefreshFft();
            RefreshDisplay();
        }

        // ---- Math (arithmetic on two channels) --------------------------------------------------------
        // Tektronix: SEL:MATH? MATH:DEFINE? ("CH1 * CH2")  MATH:VER:SCA? (V/div)  MATH:VER:POS? (divisions)
        // Keysight : FUNC:DISP? FUNC:OPER? (ADD | SUBT | MULT | DIV)  FUNC:SOUR1? FUNC:SOUR2?  FUNC:SCAL? (V/div)  FUNC:OFFS? (volts)
        // The result is computed from the two channel traces as drawn, so it follows their scale and position.
        // Without FUNC:SOUR1? / FUNC:SOUR2? in the Keysight profile the sources are taken as CH1 and CH2.
        private const int MathSamples = 200;

        private sealed class MathConfig
        {
            public string S1 = "CH1", S2 = "CH2";
            public char Op = '+';
            public double Scale = 1, OffsetVolts;
        }

        private MathConfig? _math;

        private bool _mathVisible;
        public bool MathVisible { get => _mathVisible; private set => SetField(ref _mathVisible, value); }

        private PointCollection _mathPoints = new();
        public PointCollection MathPoints { get => _mathPoints; private set => SetField(ref _mathPoints, value); }

        private string _mathReadout = "";
        /// <summary>E.g. "CH1 × CH2  2 V²/div" (empty when Math is off).</summary>
        public string MathReadout { get => _mathReadout; private set => SetField(ref _mathReadout, value); }

        public Brush MathColor { get; } = new SolidColorBrush(Color.FromRgb(0x4D, 0xD0, 0xE1));

        private static bool IsOnText(string s) =>
            s.Trim() == "1" || s.Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);

        private MathConfig? ReadMathConfig()
        {
            if (Fault) return null;
            var cfg = new MathConfig();

            if (TryQuery("SEL:MATH?", out var sel))                       // Tektronix
            {
                if (!IsOnText(sel)) return null;
                string def = TryQuery("MATH:DEFINE?", out var d) ? d.Trim().Trim('"') : "";
                var m = Regex.Match(def, @"^\s*(\w+)\s*([+\-*/])\s*(\w+)\s*$");
                if (m.Success) { cfg.S1 = m.Groups[1].Value; cfg.Op = m.Groups[2].Value[0]; cfg.S2 = m.Groups[3].Value; }
                cfg.Scale = TryQuery("MATH:VER:SCA?", out var sc) ? ParseD(sc, 1) : 1;
                double posDiv = TryQuery("MATH:VER:POS?", out var po) ? ParseD(po, 0) : 0;
                cfg.OffsetVolts = posDiv * cfg.Scale;
            }
            else if (TryQuery("FUNC:DISP?", out var fd))                  // Keysight
            {
                if (!IsOnText(fd)) return null;
                string op = TryQuery("FUNC:OPER?", out var o) ? o.Trim().ToUpperInvariant() : "ADD";
                cfg.Op = op.StartsWith("SUB", StringComparison.Ordinal) ? '-'
                       : op.StartsWith("MULT", StringComparison.Ordinal) ? '*'
                       : op.StartsWith("DIV", StringComparison.Ordinal) ? '/'
                       : op.StartsWith("ADD", StringComparison.Ordinal) ? '+' : '?';
                if (cfg.Op == '?') return null;                           // FFT, integrate, ... are not arithmetic
                if (TryQuery("FUNC:SOUR1?", out var s1)) cfg.S1 = s1.Trim();
                if (TryQuery("FUNC:SOUR2?", out var s2)) cfg.S2 = s2.Trim();
                cfg.Scale = TryQuery("FUNC:SCAL?", out var fs) ? ParseD(fs, 1) : 1;
                cfg.OffsetVolts = TryQuery("FUNC:OFFS?", out var fo) ? ParseD(fo, 0) : 0;
            }
            else return null;

            if (Math.Abs(cfg.Scale) < 1e-12) cfg.Scale = 1;
            return cfg;
        }

        private void RefreshMathState()
        {
            _math = ReadMathConfig();
            if (_math == null)
            {
                if (MathVisible) { MathVisible = false; MathPoints = new PointCollection(); }
                MathReadout = "";
                return;
            }

            string sym = _math.Op switch { '-' => "−", '*' => "×", '/' => "÷", _ => "+" };
            string unit = _math.Op == '/' ? "" : _math.Op == '*' ? "V²" : "V";
            MathReadout = $"{Canon(_math.S1)} {sym} {Canon(_math.S2)}  {Eng(_math.Scale, unit).Trim()}/div";
            MathVisible = true;
        }

        /// <summary>Volts of a channel at screen column x, read back from its own trace (RawPoints).</summary>
        private static double SignalVoltsAt(ScopeChannel c, double x)
        {
            var p = c.RawPoints;
            if (!c.Enabled || p.Count == 0) return 0;

            double y;
            if (p.Count == 1 || x <= p[0].X) y = p[0].Y;
            else if (x >= p[p.Count - 1].X) y = p[p.Count - 1].Y;
            else
            {
                int i = 1;
                while (i < p.Count && p[i].X < x) i++;
                Point a = p[i - 1], b = p[i];
                double t = b.X == a.X ? 0 : (x - a.X) / (b.X - a.X);
                y = a.Y + (b.Y - a.Y) * t;
            }
            return (PlotHeight / 2 - y) / DivisionHeight * c.VoltsPerDiv - c.Offset;
        }

        private void ComputeMathTrace()
        {
            if (_math == null) return;
            var c1 = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(_math.S1));
            var c2 = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(_math.S2));
            if (c1 == null || c2 == null) { MathPoints = new PointCollection(); return; }

            var pts = new PointCollection();
            for (int i = 0; i <= MathSamples; i++)
            {
                double x = PlotWidth * i / MathSamples;
                double a = SignalVoltsAt(c1, x), b = SignalVoltsAt(c2, x);
                double r = _math.Op switch
                {
                    '-' => a - b,
                    '*' => a * b,
                    '/' => Math.Abs(b) > 1e-9 ? a / b : 0,
                    _ => a + b
                };
                double y = Math.Clamp(PlotHeight / 2 - ((r + _math.OffsetVolts) / _math.Scale) * DivisionHeight, 0, PlotHeight);
                pts.Add(new Point(x, y));
            }
            MathPoints = pts;
        }

        // ON / 1 (Keysight BWL), ON / TWENTY (Tektronix BAND) mean limited; OFF / 0 / FULL mean full bandwidth.
        private static bool IsBandwidthLimitOn(string value)
        {
            string s = value.Trim().ToUpperInvariant();
            return s == "ON" || s == "1" || s.StartsWith("TWE", StringComparison.Ordinal) || s.StartsWith("20", StringComparison.Ordinal);
        }

        // ---- Settings read-out ------------------------------------------------------------------
        // Tektronix: CHn:COUP? CHn:PRO? HOR:POS? ACQuire:MODe? ACQuire:NUMAVg? ZOOM:STATE? ZOOM:FACTOR? ZOOM:MODE?
        // Keysight : CHANn:COUP? CHANn:PROB? TIM:POS? ACQ:TYPE? ACQ:COUN? TIM:MODE? TIM:WIND:SCAL?
        private void RefreshSettings()
        {
            foreach (var ch in Channels)
            {
                ch.Coupling = TryQuery($"{ch.Id}:COUP?", out var cpl) ? cpl.ToUpperInvariant() : "—";
                ch.ProbeAttenuation = TryQueryFirst(new[] { $"{ch.Id}:PRO?", $"{ch.Id}:PROB?" }, out var pro)
                    ? $"{ParseD(pro, 1):G3}X" : "—";
                ch.BandwidthLimited = TryQueryFirst(new[] { $"{ch.Id}:BAND?", $"{ch.Id}:BWL?" }, out var bwl)
                    && IsBandwidthLimitOn(bwl);
                ch.Inverted = TryQuery($"{ch.Id}:INV?", out var inv)
                    && (inv.Trim().Equals("ON", StringComparison.OrdinalIgnoreCase) || inv.Trim() == "1");
            }

            HorizontalPositionText = TryQueryFirst(new[] { "HOR:POS?", "TIM:POS?" }, out var hpos)
                ? Eng(ParseD(hpos, 0), "s") : "—";

            // Acquisition mode (+ the average count when averaging)
            if (TryQueryFirst(new[] { "ACQuire:MODe?", "ACQ:MOD?", "ACQ:TYPE?" }, out var acqRaw))
            {
                string a = acqRaw.ToUpperInvariant();
                if (a.StartsWith("AVE", StringComparison.Ordinal))
                {
                    string n = TryQueryFirst(new[] { "ACQuire:NUMAVg?", "ACQ:COUN?" }, out var cnt) ? $" ({ParseD(cnt, 0):0})" : "";
                    AcquisitionText = "Average" + n;
                }
                else if (a.StartsWith("PEAK", StringComparison.Ordinal)) AcquisitionText = "Peak detect";
                else if (a.StartsWith("HRES", StringComparison.Ordinal)) AcquisitionText = "High res";
                else AcquisitionText = "Sample";                         // SAMPLE (Tektronix) / NORMAL (Keysight)
            }
            else AcquisitionText = "—";

            // Zoom: Tektronix has an explicit zoom state; on the Keysight it is the delayed time base (TIM:MODE WIND).
            if (TryQuery("ZOOM:STATE?", out var zs))
            {
                bool on = zs.Equals("ON", StringComparison.OrdinalIgnoreCase) || zs == "1";
                if (!on) ZoomText = "Off";
                else
                {
                    string factor = TryQuery("ZOOM:FACTOR?", out var zf) ? zf : "";
                    string zmode = TryQuery("ZOOM:MODE?", out var zm) ? Title(zm) : "";
                    ZoomText = $"On {factor} ({zmode})".Replace(" ()", "").Replace("  ", " ");
                }
            }
            else if (TryQuery("TIM:MODE?", out var tm))
            {
                bool zoom = tm.StartsWith("WIND", StringComparison.OrdinalIgnoreCase);
                ZoomText = zoom && TryQuery("TIM:WIND:SCAL?", out var ws)
                    ? $"On {Eng(ParseD(ws, 0), "s")}/div"
                    : zoom ? "On" : "Off";
            }
            else ZoomText = "—";
        }

        private static string Title(string s) =>
            s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1).ToLowerInvariant();

        private bool TryQueryFirst(string[] queries, out string value)
        {
            foreach (var q in queries)
                if (TryQuery(q, out value))
                    return true;
            value = "";
            return false;
        }

        private bool TryQuery(string query, out string value)
        {
            value = "";
            if (!_sim.HasQuery(query)) return false;

            var resp = _sim.GetFullResponse(query).Text;
            if (string.IsNullOrWhiteSpace(resp)) return false;

            value = resp.Trim();
            return true;
        }

        private static double ParseD(string s, double fallback) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

        // A probe reached through a bank/relay hub (DutViewModel.HubLiveSignalSource)
        // is a generic ILiveSignalSource wrapper, not the real AwgChannel/etc. object
        // — "src is AwgChannel" below would silently miss it and draw a flat line
        // instead of the actual waveform. Unwrap via ILiveSignalProxy first so the
        // concrete-type checks see the real source, same as a direct (non-hub) probe.
        private static ILiveSignalSource? Unwrap(ILiveSignalSource? src) =>
            (src as ILiveSignalProxy)?.Resolve() ?? src;

        private void UpdateTraces()
        {
            RefreshAll();
            UpdateRunState();

            // TRIG FORCe: capture one fresh frame even though the scope is (or is about to be) stopped.
            bool forcedFrame = ConsumeForcedFrame();
            ApplyTrigger(Running || forcedFrame, forcedFrame);
            if (forcedFrame && !Running) _forcedStop = !_lastTriggered;
            RefreshMathState();
            RefreshRefs();
            if (!Running && !forcedFrame) { ComputeXyTrace(); return; }

            foreach (var ch in Channels)
            {
                var pts = new PointCollection();
                var src = Unwrap(ch.Probe);

                if (ch.Enabled && !Fault && src is AwgChannel awg && awg.IsLive)
                {
                    // A probe is plugged into a live AWG channel: draw its actual
                    // signal, scaled by this scope's own timebase/vertical settings —
                    // exactly what a real scope does with a real probe connected.
                    double peak = AwgPeak(awg);
                    // Input coupling: AC blocks the DC component (the AWG offset), GND disconnects the signal.
                    double acGain = ch.InputCoupling == ScopeCoupling.GND ? 0 : 1;
                    double dcLevel = ch.InputCoupling == ScopeCoupling.DC ? awg.ActualOffset : 0;
                    for (int i = 0; i < SampleCount; i++)
                    {
                        double t = ViewStart + (double)i / SampleCount * ViewSpan;   // zoom: only the zoom window is drawn
                        double angle = 2 * Math.PI * awg.Frequency * (t + _tau);
                        double raw = awg.Shape switch
                        {
                            WaveShape.Sine => peak * Math.Sin(angle),
                            WaveShape.Square => peak * Math.Sign(Math.Sin(angle)),
                            WaveShape.Triangle => peak * (2 / Math.PI) * Math.Asin(Math.Sin(angle)),
                            WaveShape.Sawtooth => peak * (2 * (angle / (2 * Math.PI) - Math.Floor(angle / (2 * Math.PI) + 0.5))),
                            WaveShape.Noise => (_rng.NextDouble() * 2 - 1) * peak,
                            WaveShape.Arb => peak * awg.ArbAt(angle / (2 * Math.PI)),
                            _ => 0
                        };
                        // Invert flips the signal around the channel's ground; the position (offset) is added after.
                        double v = (raw * acGain + dcLevel) * ch.InvertSign + ch.Offset;

                        double x = i / (double)SampleCount * PlotWidth;
                        double y = PlotHeight / 2 - (v / ch.VoltsPerDiv) * (DivisionHeight);
                        pts.Add(new Point(x, y));
                    }

                    // Also push the probe's amplitude into whatever real SCPI
                    // measurement query this channel exposes, so a real master
                    // querying the scope sees the same coupled value shown here —
                    // not just a cosmetic WPF trace with nothing behind it.
                    if (ch.InputCoupling == ScopeCoupling.GND)
                        PushGenericMeasurementOverride(ch, 0);
                    else
                        PushMeasurementOverride(ch, awg);
                }
                else if (ch.Enabled && !Fault && src != null && src.IsLive)
                {
                    // A probe is plugged into a live source with no waveform of its
                    // own (PSU, eventually DAC/Digital IO...): draw a flat line at its
                    // live Voltage, same as a real scope on a DC-coupled input.
                    // AC blocks a DC level, GND disconnects it: the line sits at the channel position.
                    double v = (ch.InputCoupling == ScopeCoupling.DC ? src.Voltage : 0) * ch.InvertSign + ch.Offset;
                    double y = PlotHeight / 2 - (v / ch.VoltsPerDiv) * (DivisionHeight);
                    pts.Add(new Point(0, y));
                    pts.Add(new Point(PlotWidth, y));

                    PushGenericMeasurementOverride(ch, v);
                }
                else if (ch.Enabled && !Fault)
                {
                    // No probe connected (or source off/faulted): flat line at
                    // this channel's own offset, same as a real scope's open input.
                    double y = PlotHeight / 2 - (ch.Offset / ch.VoltsPerDiv) * (DivisionHeight);
                    pts.Add(new Point(0, y));
                    pts.Add(new Point(PlotWidth, y));

                    ClearMeasurementOverride(ch);
                }
                ch.Points = pts;
            }

            // Math trace from the channel traces just built.
            ComputeMathTrace();
            ComputeXyTrace();

            RefreshMeasurements();
        }

        // Per-channel measurement queries (e.g. "MEASU:CH1:VAL?"), for scope models
        // that expose one per channel — harmless no-ops on models like this one that
        // only have the single global MEASU:IMM slot (see RefreshImmediateMeasurement).
        private void PushMeasurementOverride(ScopeChannel ch, AwgChannel src)
        {
            string amplitude = src.ActualAmplitude.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            if (_sim.HasQuery($"MEASU:{ch.Id}:VAL?"))
                _sim.OverrideQueryValue($"MEASU:{ch.Id}:VAL?", amplitude);

            string frequency = src.Frequency.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            if (_sim.HasQuery($"MEASU:{ch.Id}:FREQ?"))
                _sim.OverrideQueryValue($"MEASU:{ch.Id}:FREQ?", frequency);
        }

        private void ClearMeasurementOverride(ScopeChannel ch)
        {
            if (_sim.HasQuery($"MEASU:{ch.Id}:VAL?")) _sim.OverrideQueryValue($"MEASU:{ch.Id}:VAL?", null);
            if (_sim.HasQuery($"MEASU:{ch.Id}:FREQ?")) _sim.OverrideQueryValue($"MEASU:{ch.Id}:FREQ?", null);
        }

        // Same idea as PushMeasurementOverride, for a source with no waveform of its
        // own (PSU, eventually DAC/Digital IO...): only a VAL? override makes sense —
        // any stale FREQ? override from a previous AWG probe is cleared instead, since
        // a DC-like source has no frequency to report.
        private void PushGenericMeasurementOverride(ScopeChannel ch, double value)
        {
            string formatted = value.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            if (_sim.HasQuery($"MEASU:{ch.Id}:VAL?"))
                _sim.OverrideQueryValue($"MEASU:{ch.Id}:VAL?", formatted);
            if (_sim.HasQuery($"MEASU:{ch.Id}:FREQ?"))
                _sim.OverrideQueryValue($"MEASU:{ch.Id}:FREQ?", null);
        }

        /// <summary>
        /// The scope's single "immediate measurement" slot (MEASU:IMM:SOU/TYP/VAL?/
        /// UNI?) is global, not per-channel: the real master selects a channel via SOU
        /// and a measurement kind via TYP, then always queries the same VAL?/UNI?. This
        /// reads that live SOU/TYP state so VAL?/UNI? report the right quantity for the
        /// right channel, instead of always being overwritten with whichever connected
        /// channel happened to be processed last in the per-channel trace loop above.
        /// Only Frequency vs. everything-else (treated as a voltage-like reading) is
        /// distinguished for now — enough for AWG (real frequency) and any other
        /// ILiveSignalSource (no frequency of its own, so FREQuency mode reads 0 Hz,
        /// same as a real scope with nothing periodic to trigger on).
        /// </summary>
        private void RefreshImmediateMeasurement()
        {
            if (Fault) return; // Scope.Fault already forces MEASU:IMM:VAL? to overrange.
            if (!_sim.HasQuery("MEASU:IMM:VAL?")) return;

            string sou = TryQuery("MEASU:IMM:SOU?", out var souVal) ? souVal.Trim() : "";
            var ch = Channels.FirstOrDefault(c => string.Equals(c.Id, sou, StringComparison.OrdinalIgnoreCase));
            string typ = TryQuery("MEASU:IMM:TYP?", out var typVal) ? typVal.Trim().ToUpperInvariant() : "";
            bool isFrequencyType = typ.StartsWith("FREQ", StringComparison.Ordinal);

            var stats = ch != null ? StatsFor(ch) : null;

            if (stats != null && TektronixValue(typ, stats, TimePerDiv * 10, out double value, out string unit))
                SetImmediateMeasurement(value, unit);
            else if (stats != null)
                SetImmediateMeasurement(stats.Amp, "V");
            else if (isFrequencyType)
                // No live/periodic signal on this channel (open input, disconnected
                // relay, etc.) — a real scope can't measure a frequency with nothing
                // to trigger on and reports 0 Hz, not an error or a stale reading.
                SetImmediateMeasurement(0, "Hz");
            else
                // Voltage-type query with nothing connected: fall back to the XML
                // default (floating-input noise), same as an open BNC on a real scope.
                ClearImmediateMeasurement();
        }

        // =====================================================================================
        // Measurements on the acquired signal
        //
        // A channel with a live probe (AWG output, PSU...) is "acquired": its waveform is sampled
        // over the whole screen (10 x time/div) as the scope sees it — clipped to the 8 vertical
        // divisions — and the measurements a real scope offers are computed on those samples
        // (Vpp, Vmax/Vmin, mean, RMS, top/base, frequency, period, pulse widths, duty, rise/fall...).
        // They are pushed into the scope's measurement queries, so SCPI reads the same values:
        //   Keysight : MEAS:<name>? for the channel selected with MEAS:SOUR, MEAS:COUN? CHANn
        //   Tektronix: MEASU:IMM:VAL? for MEASU:IMM:SOU / MEASU:IMM:TYP
        // A channel with nothing connected keeps answering the XML defaults (unchanged behaviour).
        // =====================================================================================

        // VOLT on a real AWG is the peak-to-peak amplitude: the waveform swings +/- Amplitude/2.
        private static readonly bool AwgAmplitudeIsPeakToPeak = true;
        private static double AwgPeak(AwgChannel awg) => AwgAmplitudeIsPeakToPeak ? awg.ActualAmplitude / 2 : awg.ActualAmplitude;

        // Edge time of an ideal square wave (generator + scope bandwidth), same order as the XML default.
        private const double SquareEdgeTime = 200e-9;
        private const double SamplesPerPeriod = 40;
        private const int MinSamples = 4000;
        private const int MaxSamples = 100000;

        private sealed class ScopeStats
        {
            public double Max, Min, Pp, Mean, Rms, Std, Top, Base, Amp, Overshoot, Preshoot;
            public double Freq = double.NaN, Period = double.NaN, PWidth = double.NaN, NWidth = double.NaN;
            public double Duty = double.NaN, NDuty = double.NaN, Rise = double.NaN, Fall = double.NaN;
            public int PEdges, NEdges, PPulses, NPulses;
        }

        private readonly Dictionary<string, (string Sig, ScopeStats Stats)> _statsCache = new();

        private ScopeStats? StatsFor(ScopeChannel ch)
        {
            var src = Unwrap(ch.Probe);
            if (!ch.Enabled || Fault || src == null || !src.IsLive)
            {
                _statsCache.Remove(ch.Id);
                return null;
            }

            var awg = src as AwgChannel;
            string sig = (awg != null ? $"{awg.Shape}|{awg.ArbVersion}|{awg.Frequency:R}|{awg.ActualAmplitude:R}|{awg.ActualOffset:R}" : $"dc|{src.Voltage:R}")
                       + $"|{TimePerDiv:R}|{ch.VoltsPerDiv:R}|{ch.Offset:R}|{ch.InputCoupling}|{ch.Inverted}";
            bool noisy = awg != null && awg.Shape == WaveShape.Noise;

            if (!noisy && _statsCache.TryGetValue(ch.Id, out var cached) && cached.Sig == sig)
                return cached.Stats;

            var samples = Acquire(ch, src, out double dt);
            var stats = Analyze(samples, dt, awg != null && awg.Shape == WaveShape.Square);
            _statsCache[ch.Id] = (sig, stats);
            return stats;
        }

        // Samples of the channel's signal over the screen, as the scope's ADC would see it.
        private double[] Acquire(ScopeChannel ch, ILiveSignalSource src, out double dt)
        {
            double window = TimePerDiv * 10;
            int n = MinSamples;
            if (src is AwgChannel awg)
                n = (int)Math.Clamp(Math.Ceiling(window * Math.Abs(awg.Frequency) * SamplesPerPeriod), MinSamples, MaxSamples);
            dt = window / n;
            return SampleN(ch, src, n, window);
        }

        // n samples of the channel's signal over `window` seconds (triggered at phase 0),
        // clipped to the ADC range of the channel (+/-4 divisions, offset included).
        private double[] SampleN(ScopeChannel ch, ILiveSignalSource src, int n, double window)
        {
            double halfRange = 4 * ch.VoltsPerDiv;                 // 8 vertical divisions on screen
            double lo = -halfRange - ch.Offset, hi = halfRange - ch.Offset;
            double dt = window / n;
            double sign = ch.InvertSign;
            var v = new double[n];

            if (src is AwgChannel awg)
            {
                double peak = AwgPeak(awg);
                double acGain = ch.InputCoupling == ScopeCoupling.GND ? 0 : 1;
                double dcLevel = ch.InputCoupling == ScopeCoupling.DC ? awg.ActualOffset : 0;
                for (int i = 0; i < n; i++)
                {
                    double cycles = awg.Frequency * (i * dt);
                    double frac = cycles - Math.Floor(cycles);       // position in the period, 0..1 (triggered at phase 0)
                    double x = awg.Shape switch
                    {
                        WaveShape.Sine => Math.Sin(2 * Math.PI * frac),
                        WaveShape.Square => frac < 0.5 ? 1.0 : -1.0,
                        WaveShape.Triangle => frac < 0.25 ? 4 * frac : (frac < 0.75 ? 2 - 4 * frac : 4 * frac - 4),
                        WaveShape.Sawtooth => 2 * (frac - Math.Floor(frac + 0.5)),
                        WaveShape.Noise => _rng.NextDouble() * 2 - 1,
                        WaveShape.Arb => awg.ArbAt(frac),
                        _ => 0.0
                    };
                    v[i] = Math.Clamp((peak * x * acGain + dcLevel) * sign, lo, hi);
                }
                return v;
            }

            // Source with no waveform of its own (PSU...): a DC level.
            Array.Fill(v, Math.Clamp((ch.InputCoupling == ScopeCoupling.DC ? src.Voltage : 0) * sign, lo, hi));
            return v;
        }

        private static ScopeStats Analyze(double[] v, double dt, bool idealSquare)
        {
            var s = new ScopeStats();
            double sum = 0, sumSq = 0, max = double.MinValue, min = double.MaxValue;
            foreach (double x in v)
            {
                sum += x; sumSq += x * x;
                if (x > max) max = x;
                if (x < min) min = x;
            }
            int n = v.Length;
            s.Max = max; s.Min = min; s.Pp = max - min;
            s.Mean = sum / n;
            s.Rms = Math.Sqrt(sumSq / n);
            s.Std = Math.Sqrt(Math.Max(0, sumSq / n - s.Mean * s.Mean));
            s.Top = max; s.Base = min; s.Amp = s.Pp;
            // Flat line (DC level, e.g. a PSU output): no edge, no frequency. Top and base are both the
            // level, so Amplitude (Vtop - Vbase) is 0 as on the instrument; read a DC level with Mean/High.
            if (s.Pp < 1e-12) return s;

            // Top / base: most populated level of the upper / lower half (ties resolve to the extreme).
            const int bins = 64;
            var hist = new int[bins];
            double bw = s.Pp / bins;
            foreach (double x in v)
            {
                int b = (int)((x - min) / bw);
                hist[b >= bins ? bins - 1 : b]++;
            }
            int bestTop = bins - 1;
            for (int b = bins - 1; b >= bins / 2; b--) if (hist[b] > hist[bestTop]) bestTop = b;
            int bestBase = 0;
            for (int b = 0; b < bins / 2; b++) if (hist[b] > hist[bestBase]) bestBase = b;
            s.Top = min + (bestTop + 0.5) * bw;
            s.Base = min + (bestBase + 0.5) * bw;
            s.Amp = s.Top - s.Base;

            // Edges at the 50 % level.
            double mid = (min + max) / 2;
            var rise = Crossings(v, dt, mid, true);
            var fall = Crossings(v, dt, mid, false);
            s.PEdges = rise.Count; s.NEdges = fall.Count;

            double period = MeanDiff(rise);
            if (double.IsNaN(period)) period = MeanDiff(fall);
            if (!double.IsNaN(period) && period > 0) { s.Period = period; s.Freq = 1 / period; }

            s.PWidth = MeanWidth(rise, fall, out s.PPulses);
            s.NWidth = MeanWidth(fall, rise, out s.NPulses);
            if (!double.IsNaN(s.Period))
            {
                if (!double.IsNaN(s.PWidth)) s.Duty = s.PWidth / s.Period * 100;
                if (!double.IsNaN(s.NWidth)) s.NDuty = s.NWidth / s.Period * 100;
            }

            if (idealSquare)
            {
                s.Rise = s.Fall = SquareEdgeTime;                  // sampled edges are instantaneous: use the edge model
            }
            else
            {
                double lo10 = s.Base + 0.1 * s.Amp, hi90 = s.Base + 0.9 * s.Amp;
                s.Rise = EdgeTime(Crossings(v, dt, lo10, true), Crossings(v, dt, hi90, true), Crossings(v, dt, lo10, false));
                s.Fall = EdgeTime(Crossings(v, dt, hi90, false), Crossings(v, dt, lo10, false), Crossings(v, dt, hi90, true));
                if (s.Amp > 0)
                {
                    s.Overshoot = Math.Max(0, (s.Max - s.Top) / s.Amp * 100);
                    s.Preshoot = Math.Max(0, (s.Base - s.Min) / s.Amp * 100);
                }
            }
            return s;
        }

        // Times (linearly interpolated) at which the samples cross a level in one direction.
        private static List<double> Crossings(double[] v, double dt, double level, bool rising)
        {
            var times = new List<double>();
            for (int i = 1; i < v.Length; i++)
            {
                double a = v[i - 1], b = v[i];
                bool cross = rising ? (a < level && b >= level) : (a > level && b <= level);
                if (cross) times.Add((i - 1 + (level - a) / (b - a)) * dt);
            }
            return times;
        }

        private static double MeanDiff(List<double> t) =>
            t.Count < 2 ? double.NaN : (t[t.Count - 1] - t[0]) / (t.Count - 1);

        // Mean time from each start edge to the next end edge; also counts the complete pulses.
        private static double MeanWidth(List<double> starts, List<double> ends, out int count)
        {
            double sum = 0; count = 0; int j = 0;
            foreach (double t0 in starts)
            {
                while (j < ends.Count && ends[j] <= t0) j++;
                if (j >= ends.Count) break;
                sum += ends[j] - t0; count++;
            }
            return count == 0 ? double.NaN : sum / count;
        }

        // 10-90 % (or 90-10 %) transition time; a transition that reverses before reaching the end level is skipped.
        private static double EdgeTime(List<double> starts, List<double> ends, List<double> aborts)
        {
            double sum = 0; int count = 0;
            foreach (double t0 in starts)
            {
                double t1 = double.NaN;
                foreach (double e in ends) if (e > t0) { t1 = e; break; }
                if (double.IsNaN(t1)) continue;
                bool reversed = false;
                foreach (double a in aborts) if (a > t0 && a < t1) { reversed = true; break; }
                if (reversed) continue;
                sum += t1 - t0; count++;
            }
            return count == 0 ? double.NaN : sum / count;
        }

        private static readonly string[] KeysightMeasureNames =
        {
            "VAMPlitude", "VPP", "VRMS", "VTOP", "VBASe", "VMAX", "VMIN", "VAVerage", "SDEViation",
            "FREQuency", "PERiod", "RISetime", "FALLtime", "PWIDth", "NWIDth", "DUTYcycle", "NDUTy",
            "OVERshoot", "PREShoot", "PPULses", "NPULses", "PEDGes", "NEDGes"
        };

        private static double? KeysightValue(string name, ScopeStats s) => name.ToUpperInvariant() switch
        {
            "VAMPLITUDE" => s.Amp,
            "VPP" => s.Pp,
            "VRMS" => s.Rms,
            "VTOP" => s.Top,
            "VBASE" => s.Base,
            "VMAX" => s.Max,
            "VMIN" => s.Min,
            "VAVERAGE" => s.Mean,
            "SDEVIATION" => s.Std,
            "FREQUENCY" => s.Freq,
            "PERIOD" => s.Period,
            "RISETIME" => s.Rise,
            "FALLTIME" => s.Fall,
            "PWIDTH" => s.PWidth,
            "NWIDTH" => s.NWidth,
            "DUTYCYCLE" => s.Duty,
            "NDUTY" => s.NDuty,
            "OVERSHOOT" => s.Overshoot,
            "PRESHOOT" => s.Preshoot,
            "PPULSES" => s.PPulses,
            "NPULSES" => s.NPulses,
            "PEDGES" => s.PEdges,
            "NEDGES" => s.NEdges,
            _ => null
        };

        // MEASU:IMM:TYP value (first letters are enough, as on the instrument) -> value and unit.
        private static bool TektronixValue(string typ, ScopeStats s, double window, out double value, out string unit)
        {
            unit = "V";
            switch (typ)
            {
                case var t when t.StartsWith("FREQ"): value = double.IsNaN(s.Freq) ? 0 : s.Freq; unit = "Hz"; return true;
                case var t when t.StartsWith("PER"): value = s.Period; unit = "s"; return true;
                case var t when t.StartsWith("PK2"): value = s.Pp; return true;
                case var t when t.StartsWith("MEAN"): value = s.Mean; return true;
                case var t when t.StartsWith("RMS") || t.StartsWith("CRM"): value = s.Rms; return true;
                case var t when t.StartsWith("MAX"): value = s.Max; return true;
                case var t when t.StartsWith("MIN"): value = s.Min; return true;
                case var t when t.StartsWith("AMP"): value = s.Amp; return true;
                case var t when t.StartsWith("HIG"): value = s.Top; return true;
                case var t when t.StartsWith("LOW"): value = s.Base; return true;
                case var t when t.StartsWith("RIS"): value = s.Rise; unit = "s"; return true;
                case var t when t.StartsWith("FAL"): value = s.Fall; unit = "s"; return true;
                case var t when t.StartsWith("PWI"): value = s.PWidth; unit = "s"; return true;
                case var t when t.StartsWith("NWI"): value = s.NWidth; unit = "s"; return true;
                case var t when t.StartsWith("PDU"): value = s.Duty; unit = "%"; return true;
                case var t when t.StartsWith("NDU"): value = s.NDuty; unit = "%"; return true;
                case var t when t.StartsWith("POV"): value = s.Overshoot; unit = "%"; return true;
                case var t when t.StartsWith("NOV"): value = s.Preshoot; unit = "%"; return true;
                // A continuous signal is one burst lasting the whole record (10 divisions).
                case var t when t.StartsWith("BUR"): value = window; unit = "s"; return true;
                // Cyclic mean = mean over whole cycles; area = integral over the record; cycle area = over one period.
                case var t when t.StartsWith("CME"): value = s.Mean; return true;
                case var t when t.StartsWith("ARE"): value = s.Mean * window; unit = "Vs"; return true;
                case var t when t.StartsWith("CAR"): value = s.Mean * (double.IsNaN(s.Period) || s.Period <= 0 ? window : s.Period); unit = "Vs"; return true;
                // Edge / pulse counts over the record (no unit).
                case var t when t.StartsWith("RED"): value = s.PEdges; unit = ""; return true;
                case var t when t.StartsWith("FED"): value = s.NEdges; unit = ""; return true;
                case var t when t.StartsWith("PPU"): value = s.PPulses; unit = ""; return true;
                case var t when t.StartsWith("NPU"): value = s.NPulses; unit = ""; return true;
                default: value = 0; return false;
            }
        }

        private static string FormatNr3(double v) =>
            double.IsNaN(v) ? "+9.9E+37"
                : v.ToString("+0.00000E+000;-0.00000E+000", System.Globalization.CultureInfo.InvariantCulture);

        private static string FormatTek(double v) =>
            double.IsNaN(v) ? "9.9E37"
                : v.ToString("0.0000E0;-0.0000E0", System.Globalization.CultureInfo.InvariantCulture);

        // ---- FFT -----------------------------------------------------------------------------
        // Real spectrum of the source channel: FftSize samples of the (ADC-clipped) signal over the screen window
        // (10 divisions), windowed, radix-2 FFT, single-sided RMS. Sample rate = FftSize / window, so the frequency
        // range (0 .. Nyquist) and the resolution (1 / window) follow the timebase like on the real scope.
        // Keysight : FFT:DISP? FFT:SOUR1? FFT:WIND? FFT:VTYP? (DEC = dBV, VRMS) FFT:SCAL? FFT:OFFS? FFT:SPAN? FFT:CENT?
        //            screen centre = FFT:OFFS value, FFT:SCAL per division, span/centre in Hz.
        // Tektronix: SEL:FFT? FFT:SOU? FFT:WIN? FFT:SRCWFM? FFT:VER:SCA? (zoom 1/2/5/10 of 20 dB/div)
        //            FFT:VER:POS? (divisions) FFT:HOR:SCA? (zoom) FFT:HOR:POS? (% of Nyquist, 50 = centred).
        // A small noise floor (about -100 dBV) is added so an open input still shows a trace.
        private const int FftSize = 2048;
        private const double FftNoiseFloorVrms = 1e-5;

        private PointCollection _fftPoints = new();
        public PointCollection FftPoints { get => _fftPoints; private set => SetField(ref _fftPoints, value); }

        private bool _fftVisible;
        public bool FftVisible { get => _fftVisible; private set => SetField(ref _fftVisible, value); }

        private string _fftReadout = "";
        /// <summary>E.g. "FFT CH1 Hanning 0 Hz–102.4 kHz 10 dB/div  Pk 1 kHz +10.0 dBV".</summary>
        public string FftReadout { get => _fftReadout; private set => SetField(ref _fftReadout, value); }

        public Brush FftColor { get; } = new SolidColorBrush(Color.FromRgb(0xB3, 0x88, 0xFF));

        // Tektronix FFT:SRCWFM OFF hides the source channel's trace while the FFT is shown (see ScopeChannel.HiddenByFft).
        private void ApplyFftHidden(string? sourceId)
        {
            foreach (var c in Channels)
                c.HiddenByFft = sourceId != null && c.Id == sourceId;
        }

        private string _fftCacheSig = "";
        private double[] _fftCacheMag = Array.Empty<double>();

        private sealed class FftCfg
        {
            public bool Tek, Db = true, HideSource;
            public string SourceRaw = "", Window = "RECT";
            public double Scale = 10, Offset, PosDiv;     // per division, value at screen centre, Tektronix vertical position
            public double Span, CenterHz, ZoomH = 1, ZoomV = 1, PosH = 50;
        }

        private static string WinKey(string raw)
        {
            string w = raw.Trim().ToUpperInvariant();
            if (w.StartsWith("HANN")) return "HANN";
            if (w.StartsWith("FLAT")) return "FLAT";
            if (w.StartsWith("BHAR") || w.StartsWith("BLACK")) return "BHAR";
            return "RECT";
        }

        private static string WinName(string key) => key switch
        {
            "HANN" => "Hanning",
            "FLAT" => "Flattop",
            "BHAR" => "Blackman-Harris",
            _ => "Rectangular"
        };

        private static double[] MakeWindow(string key, int n)
        {
            var w = new double[n];
            for (int i = 0; i < n; i++)
            {
                double x = 2 * Math.PI * i / n;
                w[i] = key switch
                {
                    "HANN" => 0.5 - 0.5 * Math.Cos(x),
                    "FLAT" => 0.21557895 - 0.41663158 * Math.Cos(x) + 0.277263158 * Math.Cos(2 * x)
                              - 0.083578947 * Math.Cos(3 * x) + 0.006947368 * Math.Cos(4 * x),
                    "BHAR" => 0.35875 - 0.48829 * Math.Cos(x) + 0.14128 * Math.Cos(2 * x) - 0.01168 * Math.Cos(3 * x),
                    _ => 1.0
                };
            }
            return w;
        }

        // In-place radix-2 FFT (re.Length must be a power of two).
        private static void FftInPlace(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = i + k + len / 2;
                        double tr = re[b] * cr - im[b] * ci;
                        double ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti;
                        re[a] += tr; im[a] += ti;
                        double ncr = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = ncr;
                    }
                }
            }
        }

        // Single-sided RMS spectrum (V rms per bin, bin k = k / window Hz), corrected for the window's coherent gain:
        // a sine of amplitude A gives A / sqrt(2) in its bin.
        private static double[] ComputeSpectrum(double[] x, string windowKey)
        {
            int n = x.Length;
            var w = MakeWindow(windowKey, n);
            double cg = w.Average();
            var re = new double[n];
            var im = new double[n];
            for (int i = 0; i < n; i++) re[i] = x[i] * w[i];
            FftInPlace(re, im);

            var mag = new double[n / 2 + 1];
            for (int k = 0; k <= n / 2; k++)
            {
                double a = Math.Sqrt(re[k] * re[k] + im[k] * im[k]) / (n * cg);
                mag[k] = (k == 0 || k == n / 2) ? a : a * Math.Sqrt(2);
            }
            return mag;
        }

        private double[] SpectrumFor(ScopeChannel ch, string windowKey)
        {
            var src = Unwrap(ch.Probe);
            if (!ch.Enabled || src == null || !src.IsLive)
                return new double[FftSize / 2 + 1];                // open input: only the noise floor shows

            double window = TimePerDiv * 10;
            var awg = src as AwgChannel;
            string sig = (awg != null ? $"{awg.Shape}|{awg.ArbVersion}|{awg.Frequency:R}|{awg.ActualAmplitude:R}|{awg.ActualOffset:R}" : $"dc|{src.Voltage:R}")
                       + $"|{window:R}|{ch.VoltsPerDiv:R}|{ch.Offset:R}|{ch.InputCoupling}|{ch.Inverted}|{windowKey}";
            bool noisy = awg != null && awg.Shape == WaveShape.Noise;
            if (!noisy && sig == _fftCacheSig) return _fftCacheMag;

            var mag = ComputeSpectrum(SampleN(ch, src, FftSize, window), windowKey);
            _fftCacheSig = sig;
            _fftCacheMag = mag;
            return mag;
        }

        private FftCfg? ReadFftConfig()
        {
            if (_sim.HasQuery("FFT:DISP?"))                         // Keysight
            {
                if (!TryQuery("FFT:DISP?", out var on) || on != "1") return null;
                var c = new FftCfg { SourceRaw = TryQuery("FFT:SOUR1?", out var s) ? s : "" };
                c.Window = WinKey(TryQuery("FFT:WIND?", out var w) ? w : "");
                string vt = TryQuery("FFT:VTYP?", out var v) ? v.Trim().ToUpperInvariant() : "DEC";
                c.Db = !vt.StartsWith("VRMS");
                c.Scale = QueryD("FFT:SCAL?", c.Db ? 10 : 1);
                c.Offset = QueryD("FFT:OFFS?", 0);
                c.Span = QueryD("FFT:SPAN?", 0);
                c.CenterHz = QueryD("FFT:CENT?", 0);
                return c;
            }
            if (_sim.HasQuery("SEL:FFT?"))                          // Tektronix
            {
                if (!TryQuery("SEL:FFT?", out var on) || on != "1") return null;
                var c = new FftCfg { Tek = true, SourceRaw = TryQuery("FFT:SOU?", out var s) ? s : "" };
                c.Window = WinKey(TryQuery("FFT:WIN?", out var w) ? w : "");
                string sw = TryQuery("FFT:SRCWFM?", out var x) ? x.Trim().ToUpperInvariant() : "";
                c.HideSource = sw == "OFF" || sw == "0";
                double zv = QueryD("FFT:VER:SCA?", 1);
                c.ZoomV = zv > 0 ? zv : 1;
                c.Scale = 20 / c.ZoomV;                             // dB per division
                c.PosDiv = QueryD("FFT:VER:POS?", 0);
                c.Offset = -40;                                     // dBV at screen centre for position 0
                c.ZoomH = Math.Max(1, QueryD("FFT:HOR:SCA?", 1));
                c.PosH = QueryD("FFT:HOR:POS?", 50);
                return c;
            }
            return null;
        }

        private void RefreshFft()
        {
            var cfg = Fault ? null : ReadFftConfig();
            if (cfg == null)
            {
                ApplyFftHidden(null);                                // FFT off: the normal display is back
                if (FftVisible) { FftVisible = false; FftReadout = ""; FftPoints = new PointCollection(); }
                return;
            }

            var ch = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(cfg.SourceRaw))
                     ?? Channels.FirstOrDefault(c => c.Enabled)
                     ?? Channels.FirstOrDefault();
            double window = TimePerDiv * 10;
            if (ch == null || window <= 0) { ApplyFftHidden(null); return; }
            ApplyFftHidden(cfg.HideSource ? ch.Id : null);

            double nyq = FftSize / window / 2;                       // Nyquist frequency
            double df = 1 / window;                                  // bin spacing
            double[] mag = SpectrumFor(ch, cfg.Window);

            // Visible frequency range (never beyond 0 .. Nyquist, like the instrument's span limits).
            double span, center;
            if (cfg.Tek) { span = nyq / cfg.ZoomH; center = nyq * cfg.PosH / 100.0; }
            else { span = cfg.Span > 0 ? cfg.Span : nyq; center = cfg.CenterHz > 0 ? cfg.CenterHz : nyq / 2; }
            span = Math.Min(span, nyq);
            center = Math.Clamp(center, span / 2, nyq - span / 2);
            double f0 = center - span / 2;

            var pts = new PointCollection();
            int columns = (int)PlotWidth;
            for (int px = 0; px < columns; px++)
            {
                double fa = f0 + span * px / columns, fb = f0 + span * (px + 1) / columns;
                int lo = Math.Clamp((int)Math.Floor(fa / df), 0, mag.Length - 1);
                int hi = Math.Clamp((int)Math.Ceiling(fb / df), lo, mag.Length - 1);
                double v = 0;
                for (int k = lo; k <= hi; k++) if (mag[k] > v) v = mag[k];       // peak per screen column
                v = Math.Sqrt(v * v + FftNoiseFloorVrms * FftNoiseFloorVrms * (0.5 + _rng.NextDouble()));

                double level = cfg.Db ? 20 * Math.Log10(v) : v;
                double divs = (level - cfg.Offset) / cfg.Scale + (cfg.Tek ? cfg.PosDiv : 0);
                pts.Add(new Point(px, Math.Clamp(PlotHeight / 2 - divs * DivisionHeight, 0, PlotHeight)));
            }
            FftPoints = pts;

            // Strongest line inside the visible range (DC excluded).
            int kLo = Math.Max(1, (int)Math.Ceiling(f0 / df)), kHi = Math.Min(mag.Length - 1, (int)Math.Floor((f0 + span) / df));
            int kPk = -1;
            double best = 0;
            for (int k = kLo; k <= kHi; k++) if (mag[k] > best) { best = mag[k]; kPk = k; }
            string peak = kPk > 0 && best > FftNoiseFloorVrms
                ? $"  Pk {Eng(kPk * df, "Hz")} " + (cfg.Db ? $"{20 * Math.Log10(best):+0.0;-0.0} dBV" : Eng(best, "Vrms"))
                : "";
            string scale = cfg.Db ? $"{cfg.Scale:0.##} dB/div" : $"{Eng(cfg.Scale, "V")}/div";
            // Frequency per division (10 across) and, on the Tektronix, the horizontal / vertical zoom factors.
            string perDiv = $" ({Eng(span / 10, "Hz")}/div)";
            string zoom = cfg.Tek ? $"  Zoom H×{cfg.ZoomH:0.##} V×{cfg.ZoomV:0.##}" : "";
            FftReadout = $"FFT {ch.Name} {WinName(cfg.Window)}  {Eng(f0, "Hz")}–{Eng(f0 + span, "Hz")}{perDiv}  {scale}{zoom}{peak}";
            FftVisible = true;
        }

        // ---- Cursors --------------------------------------------------------------------------
        // Keysight: MARK:MODE (OFF | MAN), MARK:X1Y1? (source), MARK:X1P?/X2P? (s), MARK:Y1P?/Y2P? (V).
        // The positions come from the SCPI state, so a cursor set by a master appears on the screen at once.
        // MARK:XDEL? / MARK:YDEL? are published from those positions (X2 - X1, Y2 - Y1).
        // Time is read from the screen centre (10 divisions across); volts use the source channel's scale/offset,
        // the same mapping as the traces.
        // Tektronix (CURS:FUNC, CURS:SOU, CURS:VBA:POSITION1/2, CURS:HBA:POSITION1/2, ...) is not handled yet:
        // it needs the command names of the TBS plugin definition.
        private double QueryD(string query, double fallback) =>
            TryQuery(query, out var v) ? ParseD(v, fallback) : fallback;

        private static double XToPx(double seconds, double window) =>
            window > 0 ? Math.Clamp((seconds / window + 0.5) * PlotWidth, 0, PlotWidth) : 0;

        private static double YToPx(double volts, double voltsPerDiv, double offset) =>
            Math.Clamp(PlotHeight / 2 - ((volts + offset) / voltsPerDiv) * (DivisionHeight), 0, PlotHeight);

        private static string Eng(double v, string unit)
        {
            string[] prefix = { "p", "n", "µ", "m", "", "k", "M", "G" };
            int i = 4;
            double a = Math.Abs(v);
            if (a > 0)
            {
                while (a >= 1000 && i < prefix.Length - 1) { a /= 1000; v /= 1000; i++; }
                while (a < 1 && i > 0) { a *= 1000; v *= 1000; i--; }
            }
            return v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " " + prefix[i] + unit;
        }

        // ---- Waveform transfer (Tektronix): reference memories and CURVE? ------------------------------
        // The DATa: read-out settings, WFMPRE?, CURVE? and the SAVe:WAVEform reference memories are answered through
        // InstSimulator.CommandInterceptor, because the samples live here and not in the XML:
        //   SAV:WAVE CH1,REFA      copies the channel's current screen record into reference memory REFA
        //   DAT:SOU / ENC / WID / STAR / STOP / DEST   read-out settings (stored, and answered when queried)
        //   WFMPRE?                preamble of the selected source (the 16 fields of the TBS1000B)
        //   CURVE?                 samples of the selected source (CH1, CH2, REFA, REFB), ASCII integers
        // 2500 points over the 10 divisions and 25 counts per vertical division (8 bits), like the real scope:
        //   volts = (count - YOFF) * YMULT + YZERO,   YMULT = volts per division / 25,   YOFF = position * 25.
        // Binary encodings (RIBINARY ...) are answered in ASCII: a binary block cannot travel as response text.
        // The interceptor runs under the simulator's lock: it must not call back into the simulator.
        private const int WaveformPoints = 2500;
        private const double CountsPerDiv = 25;

        private sealed class WaveRecord
        {
            public string Label = "";
            public int[] Counts = Array.Empty<int>();
            public double XIncr, XZero, YMult, YOff;
        }

        private readonly Dictionary<string, WaveRecord> _refs = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _refsLock = new();          // _refs is written on the serial thread, read by the display timer

        /// <summary>Reference memories shown on the screen (TBS1052B: REFA and REFB), bound by the view.</summary>
        public ObservableCollection<ScopeRef> Refs { get; } = new()
        {
            new ScopeRef { Id = "REFA", Color = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x65)) },   // coral
            new ScopeRef { Id = "REFB", Color = new SolidColorBrush(Color.FromRgb(0x90, 0xCA, 0xF9)) }    // light blue
        };
        private readonly Dictionary<string, WaveRecord> _drawnRefs = new();   // record each Points collection was built from
        private string _datSource = "CH1", _datEnc = "ASCII", _datDest = "REFA";
        private int _datWidth = 1, _datStart = 1, _datStop = WaveformPoints;

        private static readonly Regex SavWaveRegex = new(
            @"^SAV(?:E)?:WAV(?:E(?:FORM)?)?\s+(\w+)\s*,\s*(REF[A-D])\s*$", RegexOptions.Compiled);
        private static readonly Regex DataSetRegex = new(
            @"^DAT(?:A)?:(SOU(?:RCE)?|ENC(?:DG)?|WID(?:TH)?|STAR(?:T)?|STOP|DEST(?:INATION)?)(\?|\s+(.*))?\s*$", RegexOptions.Compiled);

        private static string TekNum(double v) =>
            v.ToString("0.0E0;-0.0E0", System.Globalization.CultureInfo.InvariantCulture);

        private string? InterceptScopeCommand(string command, string upper)
        {
            try
            {
                ObserveAcquisitionCommand(upper);

                var save = SavWaveRegex.Match(upper);
                if (save.Success)
                {
                    var ch = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(save.Groups[1].Value));
                    if (ch != null)
                    {
                        var rec = CaptureRecord(ch, "Ref" + save.Groups[2].Value.Substring(3));
                        lock (_refsLock) _refs[save.Groups[2].Value] = rec;
                    }
                    return "";
                }

                var set = DataSetRegex.Match(upper);
                if (set.Success)
                {
                    string key = set.Groups[1].Value.Substring(0, 3);
                    bool isQuery = set.Groups[2].Value == "?";
                    string value = set.Groups[3].Value.Trim();
                    switch (key)
                    {
                        case "SOU": if (isQuery) return _datSource; _datSource = value; return "";
                        case "ENC": if (isQuery) return _datEnc; _datEnc = value; return "";
                        case "WID": if (isQuery) return _datWidth.ToString(); _datWidth = int.TryParse(value, out var w) ? w : 1; return "";
                        case "STA": if (isQuery) return _datStart.ToString(); _datStart = int.TryParse(value, out var a) ? a : 1; return "";
                        case "STO": if (isQuery) return _datStop.ToString(); _datStop = int.TryParse(value, out var b) ? b : WaveformPoints; return "";
                        case "DES": if (isQuery) return _datDest; _datDest = value; return "";
                    }
                }

                if (upper == "WFMPRE?" || upper == "WFMP?")
                {
                    var r = RecordFor(_datSource);
                    return r == null ? "" :
                        $"1;8;ASC;RP;MSB;{r.Counts.Length};\"{r.Label}, DC coupling, {TekNum(r.YMult * CountsPerDiv)} V/div, " +
                        $"{TekNum(r.XIncr * r.Counts.Length / 10)} s/div, {r.Counts.Length} points, Sample mode\";Y;" +
                        $"{TekNum(r.XIncr)};0;{TekNum(r.XZero)};\"s\";{TekNum(r.YMult)};0.0E0;{TekNum(r.YOff)};\"Volts\"";
                }

                if (upper == "CURVE?" || upper == "CURV?")
                {
                    var r = RecordFor(_datSource);
                    if (r == null) return "";
                    int n = r.Counts.Length;
                    int from = Math.Clamp(_datStart, 1, n), to = Math.Clamp(_datStop, from, n);
                    return string.Join(",", r.Counts.Skip(from - 1).Take(to - from + 1));
                }
            }
            catch (Exception)
            {
                return "";     // never break the serial thread on a malformed command
            }
            return null;       // not ours: normal resolution continues
        }

        private WaveRecord? RecordFor(string source)
        {
            if (source.StartsWith("REF", StringComparison.OrdinalIgnoreCase))
                return _refs.TryGetValue(source, out var r) ? r : null;
            var ch = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(source));
            return ch == null ? null : CaptureRecord(ch, ch.Name.Substring(0, 1).ToUpperInvariant() + ch.Name.Substring(1).ToLowerInvariant());
        }

        // The channel's record as the scope digitises it: the screen window sampled at 2500 points, ADC-clipped,
        // converted to signed 8-bit counts. An input with nothing connected is a flat line at ground (= YOFF).
        // A reference is drawn exactly as saved (screen position = counts / 25 divisions from the centre) and does not
        // follow later timebase / vertical changes, like the real scope. Shown only while SEL:REFx is ON.
        private void RefreshRefs()
        {
            foreach (var r in Refs)
            {
                bool on = TryQuery($"SEL:{r.Id}?", out var sel) && IsOnText(sel);
                WaveRecord? rec;
                lock (_refsLock) _refs.TryGetValue(r.Id, out rec);

                r.Enabled = on;     // the REFx card is shown while SEL:REFx is ON

                if (!on || rec == null) { if (r.Visible) r.Visible = false; continue; }

                if (!_drawnRefs.TryGetValue(r.Id, out var drawn) || !ReferenceEquals(drawn, rec))
                {
                    r.Points = RefPoints(rec);
                    _drawnRefs[r.Id] = rec;
                }
                if (!r.Visible) r.Visible = true;
            }
        }

        private static PointCollection RefPoints(WaveRecord rec)
        {
            var pts = new PointCollection();
            int n = rec.Counts.Length, cols = (int)PlotWidth;      // one point per screen column
            if (n == 0) return pts;
            double divHeight = PlotHeight / VerticalDivisions;
            for (int k = 0; k <= cols; k++)
            {
                int i = (int)Math.Round(k * (n - 1.0) / cols);
                double y = Math.Clamp(PlotHeight / 2 - rec.Counts[i] / CountsPerDiv * divHeight, 0, PlotHeight);
                pts.Add(new Point(PlotWidth * k / cols, y));
            }
            return pts;
        }

        private WaveRecord CaptureRecord(ScopeChannel ch, string label)
        {
            double window = TimePerDiv * 10;
            double vpd = ch.VoltsPerDiv > 0 ? ch.VoltsPerDiv : 1;
            var src = Unwrap(ch.Probe);
            double[] v = ch.Enabled && src != null && src.IsLive
                ? SampleN(ch, src, WaveformPoints, window)
                : new double[WaveformPoints];

            var counts = new int[WaveformPoints];
            for (int i = 0; i < counts.Length; i++)
                counts[i] = (int)Math.Clamp(Math.Round((v[i] + ch.Offset) / vpd * CountsPerDiv), -127, 127);

            return new WaveRecord
            {
                Label = label,
                Counts = counts,
                XIncr = window / WaveformPoints,
                XZero = -window / 2,
                YMult = vpd / CountsPerDiv,
                YOff = ch.Offset / vpd * CountsPerDiv
            };
        }

        // ---- Tektronix cursors (TBS1000B) -----------------------------------------------------
        // CURS:FUNC (OFF | VBARS | HBARS), CURS:SEL:SOU (CH1 | CH2 ...), CURS:VBA:POSITION1/2 (seconds),
        // CURS:HBA:POSITION1/2 (volts). Published from the positions: CURS:VBA:DELTA? (P2 - P1),
        // CURS:VBA:HDELTA? (1/DELTA), CURS:HBA:DELTA?. The aggregates CURSor:VBArs? / CURSor:HBArs?
        // ("units;position1;position2") are joined by the simulator itself (Join in the XML).
        // The FFT source (MATH:FFT) is not drawn for Tektronix cursors yet.
        private static readonly string[] TekCursorKeys =
        {
            "CURS:VBA:DELTA?", "CURS:VBA:HDELTA?", "CURS:HBA:DELTA?"
        };

        private void ClearTekCursorOverrides()
        {
            foreach (var key in TekCursorKeys)
                if (_sim.HasQuery(key)) _sim.OverrideQueryValue(key, null);
        }

        private void RefreshTekCursors()
        {
            string func = TryQuery("CURS:FUNC?", out var f) ? f.Trim().ToUpperInvariant() : "OFF";
            bool vbars = func.StartsWith("VBA", StringComparison.Ordinal);
            bool hbars = func.StartsWith("HBA", StringComparison.Ordinal);
            if (!vbars && !hbars)
            {
                if (CursorsVisible) { CursorsVisible = false; CursorReadout = ""; }
                ClearTekCursorOverrides();
                return;
            }

            string srcRaw = TryQuery("CURS:SEL:SOU?", out var sr) ? sr : "";
            var ch = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(srcRaw))
                     ?? Channels.FirstOrDefault(c => c.Enabled)
                     ?? Channels.FirstOrDefault();

            double window = TimePerDiv * 10;
            double vpd = ch != null && ch.VoltsPerDiv > 0 ? ch.VoltsPerDiv : 1;
            double off = ch?.Offset ?? 0;

            double x1 = QueryD("CURS:VBA:POSITION1?", 0), x2 = QueryD("CURS:VBA:POSITION2?", 0);
            double y1 = QueryD("CURS:HBA:POSITION1?", 0), y2 = QueryD("CURS:HBA:POSITION2?", 0);
            double dx = x2 - x1, dy = y2 - y1;

            CursorX1Px = XToPx(x1 - ViewCenter, ViewSpan);
            CursorX2Px = XToPx(x2 - ViewCenter, ViewSpan);
            CursorY1Px = YToPx(y1, vpd, off);
            CursorY2Px = YToPx(y2, vpd, off);
            CursorXVisible = vbars;
            CursorYVisible = hbars;
            CursorReadout = vbars
                ? $"ΔX {Eng(dx, "s")}   1/ΔX {(dx != 0 ? Eng(1 / Math.Abs(dx), "Hz") : "—")}"
                : $"ΔY {Eng(dy, "V")}";
            CursorsVisible = true;

            Pub("CURS:VBA:DELTA?", vbars ? FormatTek(dx) : null);
            Pub("CURS:VBA:HDELTA?", vbars && dx != 0 ? FormatTek(1 / Math.Abs(dx)) : null);
            Pub("CURS:HBA:DELTA?", hbars ? FormatTek(dy) : null);
        }

        private void Pub(string key, string? value)
        {
            if (_sim.HasQuery(key)) _sim.OverrideQueryValue(key, value);
        }

        private void ClearCursorOverrides()
        {
            if (_sim.HasQuery("MARK:XDEL?")) _sim.OverrideQueryValue("MARK:XDEL?", null);
            if (_sim.HasQuery("MARK:YDEL?")) _sim.OverrideQueryValue("MARK:YDEL?", null);
        }

        private void RefreshCursors()
        {
            if (_sim.HasQuery("CURS:FUNC?")) { RefreshTekCursors(); return; }

            string mode = TryQuery("MARK:MODE?", out var m) ? m.Trim().ToUpperInvariant() : "OFF";
            if (mode.Length == 0 || mode == "OFF")
            {
                if (CursorsVisible) { CursorsVisible = false; CursorReadout = ""; }
                ClearCursorOverrides();
                return;
            }

            string srcRaw = TryQuery("MARK:X1Y1?", out var s) ? s : "";
            var ch = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(srcRaw))
                     ?? Channels.FirstOrDefault(c => c.Enabled)
                     ?? Channels.FirstOrDefault();

            double x1 = QueryD("MARK:X1P?", 0), x2 = QueryD("MARK:X2P?", 0);
            double y1 = QueryD("MARK:Y1P?", 0), y2 = QueryD("MARK:Y2P?", 0);

            double window = TimePerDiv * 10;
            double vpd = ch != null && ch.VoltsPerDiv > 0 ? ch.VoltsPerDiv : 1;
            double off = ch?.Offset ?? 0;

            CursorX1Px = XToPx(x1 - ViewCenter, ViewSpan);
            CursorX2Px = XToPx(x2 - ViewCenter, ViewSpan);
            CursorY1Px = YToPx(y1, vpd, off);
            CursorY2Px = YToPx(y2, vpd, off);

            double dx = x2 - x1, dy = y2 - y1;
            CursorReadout = $"ΔX {Eng(dx, "s")}   1/ΔX {(dx != 0 ? Eng(1 / Math.Abs(dx), "Hz") : "—")}   ΔY {Eng(dy, "V")}";
            CursorXVisible = CursorYVisible = true;
            CursorsVisible = true;

            if (_sim.HasQuery("MARK:XDEL?")) _sim.OverrideQueryValue("MARK:XDEL?", FormatNr3(dx));
            if (_sim.HasQuery("MARK:YDEL?")) _sim.OverrideQueryValue("MARK:YDEL?", FormatNr3(dy));
        }

        // ---- Trigger ---------------------------------------------------------------------------------
        // Edge trigger on one channel, in both dialects:
        //   Keysight : TRIG:MODE? (EDGE)  TRIG:EDGE:SOUR? CHANn|EXT|LINE  TRIG:EDGE:LEV? (V)  TRIG:EDGE:SLOP? POS|NEG|EITH  TRIG:SWE? AUTO|NORM
        //   Tektronix: TRIG:MAIN:TYPE?    TRIG:MAIN:EDGE:SOU? CHn|EXT...  TRIG:MAIN:LEV? (V)  TRIG:MAIN:EDGE:SLO? RISE|FALL  TRIG:MAIN:MOD? AUTO|NORM|SINGLE
        // A periodic source (AWG) that crosses the level in the chosen direction is displayed triggered: the
        // crossing sits at the screen centre and the trace is stable ("Trig'd"). When the level is outside the
        // signal (or the source has no waveform) there is no trigger: AUTO free-runs ("Auto", the trace
        // drifts), NORMAL / SINGLE keep the last display ("Wait"). Horizontal position is not modelled
        // (the trigger point is the screen centre).
        private void ApplyTrigger(bool running, bool forcedFrame = false)
        {
            _lastTriggered = false;
            bool hasLevel = TryQueryFirst(new[] { "TRIG:EDGE:LEV?", "TRIG:MAIN:LEV?" }, out var levRaw);
            if (!hasLevel)
            {
                if (running) FreeRunStep();
                TriggerVisible = false; TriggerInfo = ""; TriggerFields = Array.Empty<ScopeField>();
                return;
            }

            TryQueryFirst(new[] { "TRIG:EDGE:SOUR?", "TRIG:MAIN:EDGE:SOU?" }, out var srcRaw);
            TryQueryFirst(new[] { "TRIG:EDGE:SLOP?", "TRIG:MAIN:EDGE:SLO?" }, out var slopeRaw);
            TryQueryFirst(new[] { "TRIG:SWE?", "TRIG:MAIN:MOD?" }, out var modeRaw);
            TryQueryFirst(new[] { "TRIG:MODE?", "TRIG:MAIN:TYPE?" }, out var typeRaw);
            var extraFields = BuildTriggerExtra();

            string type = typeRaw.ToUpperInvariant();
            string typeText = type.StartsWith("PUL", StringComparison.Ordinal) || type.StartsWith("GLIT", StringComparison.Ordinal) ? "Pulse"
                            : type.Length == 0 || type.StartsWith("EDGE", StringComparison.Ordinal) ? "Edge"
                            : Title(typeRaw);
            string modeUpper = modeRaw.ToUpperInvariant();
            string modeText = modeUpper.StartsWith("NORM", StringComparison.Ordinal) ? "Normal"
                            : modeUpper.StartsWith("SING", StringComparison.Ordinal) ? "Single" : "Auto";

            if (type.Length > 0 && !type.StartsWith("EDGE", StringComparison.Ordinal))
            {
                // Pulse trigger: width of the source's pulses compared with the WHEN / WIDTH settings (see ApplyPulseTrigger).
                // Video trigger: no video signal is simulated, so it never triggers (AUTO free-runs, NORMAL / SINGLE wait).
                bool autoMode = !(modeUpper.StartsWith("NORM", StringComparison.Ordinal) || modeUpper.StartsWith("SING", StringComparison.Ordinal));
                if (typeText == "Pulse")
                    _lastTriggered = ApplyPulseTrigger(running, forcedFrame, autoMode, levRaw);
                else
                {
                    if (running) FreeRunStep();
                    TriggerVisible = false;
                    TriggerInfo = running ? (forcedFrame ? "Forced" : autoMode ? "Auto" : "Wait") : (_forcedStop ? "Forced" : "");
                    Pub("TRIG:STATE?", !running ? null : autoMode ? "AUTO" : "READY");
                }
                var fields = new List<ScopeField> { new ScopeField("Type", typeText) };
                if (typeText == "Pulse") fields.AddRange(PulseTriggerFields(levRaw));
                else if (type.StartsWith("VID", StringComparison.Ordinal)) fields.AddRange(VideoTriggerFields());
                fields.Add(new ScopeField("Mode", modeText));
                fields.AddRange(extraFields);
                TriggerFields = fields;
                return;
            }

            double level = ParseD(levRaw, 0);
            string slope = slopeRaw.ToUpperInvariant();
            bool rising = !(slope.StartsWith("NEG", StringComparison.Ordinal) || slope.StartsWith("FALL", StringComparison.Ordinal));
            string mode = modeRaw.ToUpperInvariant();
            bool auto = !(mode.StartsWith("NORM", StringComparison.Ordinal) || mode.StartsWith("SING", StringComparison.Ordinal));

            var srcCh = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(srcRaw));
            if (srcCh != null)
            {
                double vpd = srcCh.VoltsPerDiv > 0 ? srcCh.VoltsPerDiv : 1;
                TriggerLevelPx = YToPx(level, vpd, srcCh.Offset);
                TriggerMarkerTop = TriggerLevelPx - 4;
                TriggerBrush = srcCh.TraceColor;
                TriggerVisible = srcCh.Enabled;
            }
            else
                TriggerVisible = false;                 // EXT / AC LINE: no on-screen level

            bool triggered = false;
            var probe = srcCh != null && srcCh.Enabled && !Fault ? Unwrap(srcCh.Probe) : null;
            if (probe is AwgChannel awg && awg.IsLive && awg.Frequency > 0 && awg.Shape != WaveShape.Noise
                && TryFindTriggerPhase(awg, level, rising, out double frac))
            {
                triggered = true;
                if (running)
                {
                    double period = 1.0 / awg.Frequency;
                    double tCenter = TimePerDiv * 10 / 2;
                    double tau = (frac * period - tCenter) % period;
                    _tau = tau < 0 ? tau + period : tau;
                }
            }
            else if (running && (auto || forcedFrame))
                FreeRunStep();                          // AUTO without a trigger: the trace free-runs

            _lastTriggered = triggered;
            string status = !running ? "Stop" : triggered ? "Trig'd" : forcedFrame ? "Forced" : auto ? "Auto" : "Wait";
            string srcText = srcCh != null ? srcCh.Name : srcRaw;
            // State row = live acquisition status only (Stop / Auto / Wait / Trig'd); source, slope and level are in the Trigger row.
            TriggerInfo = running ? status : (_forcedStop ? "Forced" : "");   // when stopped the RUN/STOP badge already says it

            // Full trigger settings: type, source, slope, level, mode, then coupling / holdoff when the XML has them.
            TriggerFields = new[]
            {
                new ScopeField("Type", typeText),
                new ScopeField("Src", srcText),
                new ScopeField("Slope", rising ? "Rising" : "Falling"),
                new ScopeField("Lvl", Eng(level, "V")),
                new ScopeField("Mode", modeText)
            }.Concat(extraFields).ToList();

            // Tektronix TRIG:STATE? (AUTO / READY / TRIGGER); Keysight has no equivalent query here.
            Pub("TRIG:STATE?", !running ? null : triggered ? "TRIGGER" : auto ? "AUTO" : "READY");
        }

        // Pulse-width trigger (TBS: TRIG:MAIN:TYPE PULSE). The width of the source's pulses (time above the level for
        // POSITIVE, below it for NEGATIVE) is compared with TRIG:MAIN:PUL:WID:WID according to WHEN:
        //   EQUAL    width = WID (within +/-5 %)     NOTEQUAL width differs from WID (more than 5 %)
        //   INSIDE   width < WID                     OUTSIDE  width > WID (time-out trigger)
        // A matching pulse triggers ("Trig'd", TRIG:STATE? = TRIGGER, stable trace on the trailing edge). Otherwise
        // AUTO free-runs and NORMAL / SINGLE wait (TRIG:STATE? = READY), as on the real scope.
        private bool ApplyPulseTrigger(bool running, bool forcedFrame, bool auto, string levRaw)
        {
            TryQueryFirst(new[] { "TRIG:MAIN:PUL:SOU?", "TRIG:MAIN:PULSE:SOURCE?" }, out var srcRaw);
            TryQueryFirst(new[] { "TRIG:MAIN:PUL:WID:POL?", "TRIG:MAIN:PULSE:WIDTH:POLARITY?" }, out var polRaw);
            TryQueryFirst(new[] { "TRIG:MAIN:PUL:WID:WHEN?", "TRIG:MAIN:PULSE:WIDTH:WHEN?" }, out var whenRaw);
            TryQueryFirst(new[] { "TRIG:MAIN:PUL:WID:WID?", "TRIG:MAIN:PULSE:WIDTH:WIDTH?" }, out var widRaw);

            double level = ParseD(levRaw, 0);
            double target = ParseD(widRaw, 0);
            bool positive = !polRaw.Trim().ToUpperInvariant().StartsWith("NEG", StringComparison.Ordinal);
            string w = whenRaw.Trim().ToUpperInvariant();
            string cond = w.StartsWith("NOT", StringComparison.Ordinal) ? "NE"
                        : w.StartsWith("IN", StringComparison.Ordinal) ? "IN"
                        : w.StartsWith("OUT", StringComparison.Ordinal) ? "OUT" : "EQ";

            var srcCh = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(srcRaw));
            if (srcCh != null)
            {
                double vpd = srcCh.VoltsPerDiv > 0 ? srcCh.VoltsPerDiv : 1;
                TriggerLevelPx = YToPx(level, vpd, srcCh.Offset);
                TriggerMarkerTop = TriggerLevelPx - 4;
                TriggerBrush = srcCh.TraceColor;
                TriggerVisible = srcCh.Enabled;
            }
            else
                TriggerVisible = false;

            bool triggered = false;
            var probe = srcCh != null && srcCh.Enabled && !Fault ? Unwrap(srcCh.Probe) : null;
            if (probe is AwgChannel awg && awg.IsLive && awg.Frequency > 0 && awg.Shape != WaveShape.Noise
                && TryMeasurePulse(awg, level, positive, out double widthFrac, out double leadFrac, out double trailFrac))
            {
                double period = 1.0 / awg.Frequency;
                double width = widthFrac * period;
                double tol = Math.Max(0.05 * target, 1e-9);
                triggered = cond switch
                {
                    "IN" => width < target,
                    "OUT" => width > target,
                    "NE" => Math.Abs(width - target) > tol,
                    _ => Math.Abs(width - target) <= tol
                };

                if (triggered && running)
                {
                    // Trailing edge at the screen centre (time-out trigger: WID after the leading edge).
                    double edgeFrac = cond == "OUT" ? leadFrac + target / period : trailFrac;
                    double tCenter = TimePerDiv * 10 / 2;
                    double tau = (edgeFrac * period - tCenter) % period;
                    _tau = tau < 0 ? tau + period : tau;
                }
            }

            if (!triggered && running && (auto || forcedFrame))
                FreeRunStep();

            string status = !running ? "Stop" : triggered ? "Trig'd" : forcedFrame ? "Forced" : auto ? "Auto" : "Wait";
            TriggerInfo = running ? status : (_forcedStop ? "Forced" : "");
            Pub("TRIG:STATE?", !running ? null : triggered ? "TRIGGER" : auto ? "AUTO" : "READY");
            return triggered;
        }

        // One period of the AWG waveform: width (fraction of the period) of the pulse above (positive) or below
        // (negative) the level, with the positions of its leading and trailing edges (fraction of the period).
        // False when the waveform never crosses the level (no pulse).
        private static bool TryMeasurePulse(AwgChannel awg, double level, bool positive,
            out double widthFrac, out double leadFrac, out double trailFrac)
        {
            const int n = 4000;
            double peak = AwgPeak(awg);
            var inside = new bool[n];
            int count = 0;
            for (int i = 0; i < n; i++)
            {
                double v = WaveSample(awg, (double)i / n) * peak + awg.ActualOffset;
                inside[i] = positive ? v > level : v < level;
                if (inside[i]) count++;
            }

            widthFrac = leadFrac = trailFrac = 0;
            if (count == 0 || count == n) return false;

            int lead = 0;
            while (!(inside[lead] && !inside[(lead - 1 + n) % n])) lead++;   // first leading edge (cyclic)
            int len = 0;
            while (inside[(lead + len) % n]) len++;

            widthFrac = (double)len / n;
            leadFrac = (double)lead / n;
            trailFrac = ((lead + len) % n) / (double)n;
            return true;
        }

        // Pulse-width trigger: TRIG:MAIN:PUL:SOU? / :WID:POL? / :WID:WHEN? / :WID:WID? (+ the trigger level).
        private List<ScopeField> PulseTriggerFields(string levRaw)
        {
            var f = new List<ScopeField>();

            if (TryQueryFirst(new[] { "TRIG:MAIN:PUL:SOU?", "TRIG:MAIN:PULSE:SOURCE?" }, out var src))
            {
                var ch = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(src));
                f.Add(new ScopeField("Src", ch != null ? ch.Name : src));
            }

            if (TryQueryFirst(new[] { "TRIG:MAIN:PUL:WID:POL?", "TRIG:MAIN:PULSE:WIDTH:POLARITY?" }, out var pol))
                f.Add(new ScopeField("Pol", pol.Trim().ToUpperInvariant().StartsWith("NEG", StringComparison.Ordinal) ? "Negative" : "Positive"));

            if (TryQueryFirst(new[] { "TRIG:MAIN:PUL:WID:WHEN?", "TRIG:MAIN:PULSE:WIDTH:WHEN?" }, out var when))
            {
                string w = when.Trim().ToUpperInvariant();
                f.Add(new ScopeField("When",
                    w.StartsWith("NOT", StringComparison.Ordinal) ? "≠ (not equal)"
                    : w.StartsWith("IN", StringComparison.Ordinal) ? "< (inside)"
                    : w.StartsWith("OUT", StringComparison.Ordinal) ? "> (outside)"
                    : "= (equal)"));
            }

            if (TryQueryFirst(new[] { "TRIG:MAIN:PUL:WID:WID?", "TRIG:MAIN:PULSE:WIDTH:WIDTH?" }, out var width))
                f.Add(new ScopeField("Width", Eng(ParseD(width, 0), "s")));

            if (!string.IsNullOrWhiteSpace(levRaw))
                f.Add(new ScopeField("Lvl", Eng(ParseD(levRaw, 0), "V")));

            return f;
        }

        // Video trigger: TRIG:MAIN:VID:SOU? / :SYNC? / :LINE? (line-number sync only) / :POL? / :STAND?.
        private List<ScopeField> VideoTriggerFields()
        {
            var f = new List<ScopeField>();

            if (TryQueryFirst(new[] { "TRIG:MAIN:VID:SOU?", "TRIG:MAIN:VIDEO:SOURCE?" }, out var src))
            {
                var ch = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(src));
                f.Add(new ScopeField("Src", ch != null ? ch.Name : src));
            }

            if (TryQueryFirst(new[] { "TRIG:MAIN:VID:SYNC?", "TRIG:MAIN:VIDEO:SYNC?" }, out var sync))
            {
                string s = sync.Trim().ToUpperInvariant();
                bool lineNum = s.StartsWith("LINEN", StringComparison.Ordinal);
                f.Add(new ScopeField("Sync",
                    lineNum ? "Line number"
                    : s.StartsWith("LINE", StringComparison.Ordinal) ? "All lines"
                    : s.StartsWith("ODD", StringComparison.Ordinal) ? "Odd field"
                    : s.StartsWith("EVEN", StringComparison.Ordinal) ? "Even field"
                    : "All fields"));
                if (lineNum && TryQueryFirst(new[] { "TRIG:MAIN:VID:LINE?", "TRIG:MAIN:VIDEO:LINE?" }, out var line))
                    f.Add(new ScopeField("Line", line.Trim()));
            }

            if (TryQueryFirst(new[] { "TRIG:MAIN:VID:POL?", "TRIG:MAIN:VIDEO:POLARITY?" }, out var pol))
                f.Add(new ScopeField("Pol", pol.Trim().ToUpperInvariant().StartsWith("INV", StringComparison.Ordinal) ? "Inverted" : "Normal"));

            if (TryQueryFirst(new[] { "TRIG:MAIN:VID:STAND?", "TRIG:MAIN:VIDEO:STANDARD?" }, out var std))
                f.Add(new ScopeField("Std", std.Trim().ToUpperInvariant().StartsWith("PAL", StringComparison.Ordinal) ? "PAL" : "NTSC"));

            return f;
        }

        // Trigger coupling (Tektronix TRIG:MAIN:EDGE:COUP? AC|DC|HFREJ|LFREJ|NOISEREJ; Keysight TRIG:EDGE:COUP? AC|DC|LFR)
        // and holdoff (TRIG:MAIN:HOLDOFF:VAL? / TRIG:HOLD?). Only what the loaded XML answers is shown.
        private List<ScopeField> BuildTriggerExtra()
        {
            var fields = new List<ScopeField>();

            if (TryQueryFirst(new[] { "TRIG:MAIN:EDGE:COUP?", "TRIG:EDGE:COUP?", "TRIG:COUP?" }, out var cpl))
            {
                string c = cpl.Trim().ToUpperInvariant();
                string text = c.StartsWith("HF", StringComparison.Ordinal) ? "HFRej"
                            : c.StartsWith("LF", StringComparison.Ordinal) ? "LFRej"
                            : c.StartsWith("NOI", StringComparison.Ordinal) ? "NoiseRej"
                            : c;                                            // AC / DC
                if (text.Length > 0) fields.Add(new ScopeField("Cpl", text));
            }

            if (TryQueryFirst(new[] { "TRIG:MAIN:HOLDOFF:VAL?", "TRIG:MAIN:HOLD:VAL?", "TRIG:HOLD?" }, out var hold))
                fields.Add(new ScopeField("Hold", Eng(ParseD(hold, 0), "s")));

            return fields;
        }

        // Same visual drift as before: about 0.15 rad of the first live AWG per refresh.
        private void FreeRunStep()
        {
            double f = 1000;
            foreach (var c in Channels)
                if (c.Enabled && Unwrap(c.Probe) is AwgChannel a && a.IsLive && a.Frequency > 0) { f = a.Frequency; break; }
            _tau += 0.15 / (2 * Math.PI * f);
        }

        private static double WaveSample(AwgChannel awg, double frac)
        {
            frac -= Math.Floor(frac);
            return awg.Shape switch
            {
                WaveShape.Arb => awg.ArbAt(frac),
                WaveShape.Sine => Math.Sin(2 * Math.PI * frac),
                WaveShape.Square => frac < 0.5 ? 1.0 : -1.0,
                WaveShape.Triangle => frac < 0.25 ? 4 * frac : (frac < 0.75 ? 2 - 4 * frac : 4 * frac - 4),
                WaveShape.Sawtooth => 2 * (frac - Math.Floor(frac + 0.5)),
                _ => 0.0
            };
        }

        // Position in the period (0..1) where the AWG waveform crosses the level in the given direction.
        private static bool TryFindTriggerPhase(AwgChannel awg, double level, bool rising, out double frac)
        {
            const int n = 4000;
            double peak = AwgPeak(awg);
            double a = WaveSample(awg, 0) * peak + awg.ActualOffset;
            for (int k = 0; k < n; k++)
            {
                double b = WaveSample(awg, (double)(k + 1) / n) * peak + awg.ActualOffset;
                bool cross = rising ? (a < level && b >= level) : (a > level && b <= level);
                if (cross)
                {
                    frac = (k + (level - a) / (b - a)) / n;
                    frac -= Math.Floor(frac);
                    return true;
                }
                a = b;
            }
            frac = 0;
            return false;
        }

        private void RefreshMeasurements()
        {
            if (Fault) return;
            RefreshKeysightMeasurements();
            RefreshImmediateMeasurement();
        }

        private void RefreshKeysightMeasurements()
        {
            if (!_sim.HasQuery("MEAS:SOUR?")) return;

            string souRaw = TryQuery("MEAS:SOUR?", out var sv) ? sv : "";
            var srcCh = Channels.FirstOrDefault(c => Canon(c.Id) == Canon(souRaw));
            var srcStats = srcCh != null ? StatsFor(srcCh) : null;

            foreach (string name in KeysightMeasureNames)
            {
                string key = $"MEAS:{name}?";
                if (!_sim.HasQuery(key)) continue;
                double? val = srcStats != null ? KeysightValue(name, srcStats) : null;
                _sim.OverrideQueryValue(key, val.HasValue ? FormatNr3(val.Value) : null);
            }

            // :MEASure:<name>? [<source>] — the optional source form (MEAS:VPP? CHAN2) measures that channel.
            foreach (var ch in Channels)
            {
                var chStats = StatsFor(ch);
                foreach (string name in KeysightMeasureNames)
                {
                    string key = $"MEAS:{name}? {ch.Id}";
                    if (!_sim.HasQuery(key)) continue;
                    double? val = chStats != null ? KeysightValue(name, chStats) : null;
                    _sim.OverrideQueryValue(key, val.HasValue ? FormatNr3(val.Value) : null);
                }
            }

            // Hardware counter: frequency of the channel (0 Hz when there is nothing periodic).
            foreach (var ch in Channels)
            {
                string key = $"MEAS:COUN? {ch.Id}";
                if (!_sim.HasQuery(key)) continue;
                var st = StatsFor(ch);
                _sim.OverrideQueryValue(key, st != null ? FormatNr3(double.IsNaN(st.Freq) ? 0 : st.Freq) : null);
            }
            if (_sim.HasQuery("MEAS:COUN?"))
                _sim.OverrideQueryValue("MEAS:COUN?",
                    srcStats != null ? FormatNr3(double.IsNaN(srcStats.Freq) ? 0 : srcStats.Freq) : null);

            // Tektronix hardware counter: COUNTERFreq:CHnValue? is the frequency of that channel. A channel with
            // nothing periodic on it reads 0 Hz (never the XML's placeholder value), like a real counter.
            foreach (var ch in Channels)
            {
                string key = $"COUNTERFreq:{ch.Id}Value?";
                if (!_sim.HasQuery(key)) continue;
                var st = StatsFor(ch);
                _sim.OverrideQueryValue(key, FormatNr3(st != null && !double.IsNaN(st.Freq) ? st.Freq : 0));
            }
        }

        // Front-panel probe-compensation output: 0-5 V square, 1 kHz.
        // Owned by the scope, so it does not depend on any AWG instrument or model.
        // LoadOhms/ActualLoadOhms = Hi-Z so OutputScale = 1 (the 50 ohm default would double the amplitude).
        public AwgChannel ProbeComp { get; } = new AwgChannel
        {
            Name = "Scope_Probe_Comp",
            Shape = WaveShape.Square,
            Frequency = 1000,
            Amplitude = 5.0,
            Offset = 2.5,
            LoadOhms = double.PositiveInfinity,
            ActualLoadOhms = double.PositiveInfinity,
            OutputOn = true
        };


        private void SetImmediateMeasurement(double value, string unit)
        {
            if (_sim.HasQuery("MEASU:IMM:VAL?"))
                _sim.OverrideQueryValue("MEASU:IMM:VAL?", FormatTek(value));
            if (_sim.HasQuery("MEASU:IMM:UNI?"))
                _sim.OverrideQueryValue("MEASU:IMM:UNI?", unit);
        }

        private void ClearImmediateMeasurement()
        {
            if (_sim.HasQuery("MEASU:IMM:VAL?")) _sim.OverrideQueryValue("MEASU:IMM:VAL?", null);
            if (_sim.HasQuery("MEASU:IMM:UNI?")) _sim.OverrideQueryValue("MEASU:IMM:UNI?", null);
        }
    }
}