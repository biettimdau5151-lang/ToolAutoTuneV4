
using NAudio.Dsp;
using NAudio.Midi;
using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AutoTuneTool
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        private MidiIn? midiIn;
        private IntPtr midiOutHandle = IntPtr.Zero;
        private readonly List<uint> midiOutputDeviceIds = new();
        private DispatcherTimer? timer;
        private DispatcherTimer? midiSendTimer;
        private DispatcherTimer? tonePauseTimer;

        private WasapiLoopbackCapture? loopbackCapture;
        private DispatcherTimer? autoDetectTimer;
        private readonly Queue<float> loopbackMonoBuffer = new();
        private readonly object loopbackBufferLock = new();

        private bool isAutoDetectRunning;
        private bool isAnalysisRunning;
        private int captureSampleRate = 44100;
        private int captureChannels = 2;

        private int timerSeconds = 5;
        private double _currentPitchValue = 0.0;

        private bool hasDetectionResult;
        private int lastDetectedTempo;
        private int lastDetectedKeyIndex;
        private int lastDetectedScaleIndex;
        private DateTime lastDetectionAppliedUtc = DateTime.MinValue;
        private string lastAnalyzerSource = "C++ Service";
        private readonly Queue<DetectionResult> detectionHistory = new();

        private const int AutoDetectIntervalMs = 1200;
        private const int AutoDetectMinBufferSeconds = 4;
        private const int AutoDetectMaxBufferSeconds = 16;
        private const int AnalyzerRequestSeconds = 12;
        private const int MidiSendIntervalSeconds = 5;
        private const int DetectionHistorySize = 6;
        private const double MinReliableConfidence = 0.12;
        private const string AnalyzerServiceExeName = "AutoTuneAnalyzerService.exe";
        private const int AnalyzerQueryTimeoutMs = 20000;
        private const int TonePauseSeconds = 10;

        private const int CubaseKeyScaleChannel = 1;
        private const int CubaseKeyCc = 20;
        private const int CubaseScaleCc = 9;
        private static readonly bool UseFixedAutoTune15ScaleMap = true;
        private Process? analyzerServiceProcess;
        private bool isKeyScaleSendPaused;
        private DateTime keyScalePauseUntilUtc = DateTime.MinValue;
        private DateTime nextAutoSendAtUtc = DateTime.MinValue;
        private readonly object midiDesktopLogLock = new();
        private string? midiDesktopLogPath;
        private readonly Dictionary<string, SavedSongEntry> savedSongsByVideoId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> savedVideoIdByUrl = new(StringComparer.Ordinal);
        private string? songLibraryPath;
        private DateTime lastYoutubeScanUtc = DateTime.MinValue;
        private DateTime lastYoutubeBrowserResolveUtc = DateTime.MinValue;
        private string? lastYoutubeBrowserVideoId;
        private string? lastYoutubeBrowserUrl;
        private string? lastResolvedYoutubeVideoId;
        private string? lastResolvedYoutubeUrl;
        private string? lastAppliedSavedVideoId;
        private string? lastNotFoundVideoId;
        private int youtubeResolveMissCount;
        private bool isAutoDoToggleBusy;
        private bool isSaveSongBusy;
        private readonly object cubaseSnapshotLock = new();
        private int? cubaseSnapshotKeyCcValue;
        private int? cubaseSnapshotScaleCcValue;
        private string? cubaseSnapshotKeyName;
        private string? cubaseSnapshotScaleName;
        private DateTime cubaseSnapshotUpdatedUtc = DateTime.MinValue;
        private bool useSavedCcOverride;
        private int savedOverrideKeyCcValue;
        private int savedOverrideScaleCcValue;
        private string savedOverrideKeyName = "";
        private string savedOverrideScaleName = "";

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        private bool _vangOn = true;
        public bool VangOn { get => _vangOn; set { _vangOn = value; OnPropertyChanged(); } }

        private bool _tuneOn = true;
        public bool TuneOn { get => _tuneOn; set { _tuneOn = value; OnPropertyChanged(); } }

        private bool _micOn = true;
        public bool MicOn { get => _micOn; set { _micOn = value; OnPropertyChanged(); } }

        private string _beatValueDisplay = "0.0";
        public string BeatValueDisplay { get => _beatValueDisplay; set { _beatValueDisplay = value; OnPropertyChanged(); } }

        private string _statusDisplayText = "C CHROMATIC";
        public string StatusDisplayText { get => _statusDisplayText; set { _statusDisplayText = value; OnPropertyChanged(); } }

        private bool _isDownToneActive;
        public bool IsDownToneActive { get => _isDownToneActive; set { _isDownToneActive = value; OnPropertyChanged(); } }

        private bool _isUpToneActive;
        public bool IsUpToneActive { get => _isUpToneActive; set { _isUpToneActive = value; OnPropertyChanged(); } }

        private readonly string[] NoteNames = { "C", "C#", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" };
        private int currentVocalNoteIndex;

        // Scale order follows the Auto-Tune dropdown screenshot exactly.
        private static readonly ScaleDefinition[] ScaleDefinitions =
        {
            new("Major", true, 0, 2, 4, 5, 7, 9, 11),
            new("Minor", true, 0, 2, 3, 5, 7, 8, 10),
            new("Chromatic", true, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Ling Ln", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Scholar's", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Greek Dia", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Greek Chr", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Greek En", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Pythagor", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Just Major", false, 0, 2, 4, 5, 7, 9, 11),
            new("Just Minor", false, 0, 2, 3, 5, 7, 8, 10),
            new("Meantone", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Werck III", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Vallotti", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Barnes", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Indian", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Slendro", false, 0, 2, 5, 7, 9),
            new("Pelog", false, 0, 1, 3, 7, 8),
            new("Arabic 1", false, 0, 1, 4, 5, 7, 8, 11),
            new("Arabic 2", false, 0, 1, 4, 5, 7, 8, 10),
            new("19 Tone", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("24 Tone", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("31 Tone", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("53 Tone", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Partch", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Carlos A", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Carlos B", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Carlos G", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
            new("Harmonic", false, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
        };
        // Fixed CC values at bucket centers to avoid off-by-one index jumps in Cubase.
        private static readonly int[] AutoTuneKeyCcValues = BuildDiscreteCcMidpointMap(12);
        private static readonly int[] AutoTuneScaleCcValues = BuildDiscreteCcMidpointMap(ScaleDefinitions.Length);
        private static readonly (string Name, int CcValue)[] AutoTune15ScaleCcMap =
        {
            ("Chromatic", 0),
            ("Major", 9),
            ("Minor", 18),
            ("Harmonic Minor", 27),
            ("Jazz Melodic Minor", 36),
            ("Dorian", 45),
            ("Phrygian", 54),
            ("Lydian", 63),
            ("Mixolydian", 72),
            ("Locrian", 81),
            ("Major Pentatonic", 90),
            ("Minor Pentatonic", 99),
            ("Blues", 108),
            ("Whole Tone", 117),
            ("Diminished", 127),
        };

        // Hybrid key profiles for robust Major/Minor detection.
        private static readonly double[] MajorKeyProfile = NormalizeProfile(new[] { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 });
        private static readonly double[] MinorKeyProfile = NormalizeProfile(new[] { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 });
        private static readonly double[] MajorTemperleyProfile = NormalizeProfile(new[] { 0.748, 0.060, 0.488, 0.082, 0.670, 0.460, 0.096, 0.715, 0.104, 0.366, 0.057, 0.400 });
        private static readonly double[] MinorTemperleyProfile = NormalizeProfile(new[] { 0.712, 0.084, 0.474, 0.618, 0.049, 0.460, 0.105, 0.747, 0.404, 0.067, 0.133, 0.330 });
        private static readonly bool[] MajorScaleMask = BuildScaleMask(0, 2, 4, 5, 7, 9, 11);
        private static readonly bool[] MinorScaleMask = BuildScaleMask(0, 2, 3, 5, 7, 8, 10);
        private static readonly string[] BrowserProcessNames = { "chrome", "msedge", "firefox", "opera", "brave" };

        private readonly int beatCC = 10;

        private const int CC_VANG_DAI = 24;
        private const int CC_VANG_NGAN = 25;
        private const int CC_DELAY = 26;
        private const int CC_TUNE = 40;
        private const int CC_MIC = 60;
        private const int CC_VANG = 80;
        private const uint MMSYSERR_NOERROR = 0;
        private const int YoutubeScanIntervalMs = 1000;
        private const int YoutubeBrowserResolveIntervalMs = 2500;
        private const int CubaseSnapshotValidSeconds = 20;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MIDIOUTCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public ushort wTechnology;
            public ushort wVoices;
            public ushort wNotes;
            public ushort wChannelMask;
            public uint dwSupport;
        }

        [DllImport("winmm.dll", EntryPoint = "midiOutGetNumDevs")]
        private static extern uint midiOutGetNumDevs();

        [DllImport("winmm.dll", EntryPoint = "midiOutGetDevCapsW", CharSet = CharSet.Unicode)]
        private static extern uint midiOutGetDevCaps(uint uDeviceID, out MIDIOUTCAPS caps, uint cbMidiOutCaps);

        [DllImport("winmm.dll", EntryPoint = "midiOutOpen")]
        private static extern uint midiOutOpen(out IntPtr lphmo, uint uDeviceID, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

        [DllImport("winmm.dll", EntryPoint = "midiOutShortMsg")]
        private static extern uint midiOutShortMsg(IntPtr hmo, uint dwMsg);

        [DllImport("winmm.dll", EntryPoint = "midiOutReset")]
        private static extern uint midiOutReset(IntPtr hmo);

        [DllImport("winmm.dll", EntryPoint = "midiOutClose")]
        private static extern uint midiOutClose(IntPtr hmo);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        public MainWindow()
        {
            InitializeComponent();
            DataContext = this;
            UpdateBeatPitch(0.0);
            UpdateStatusDisplay("C CHROMATIC | -- BPM");
            UpdateSendCycleStatus("Da Send Tone");
            InitDesktopMidiLog();
            InitSongLibrary();
            Loaded += Window_Loaded;
            InitTimer();
            InitAutoDetectTimer();
            InitMidiSendTimer();
            InitTonePauseTimer();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            Properties.Settings.Default.Save();
            timer?.Stop();
            autoDetectTimer?.Stop();
            midiSendTimer?.Stop();
            tonePauseTimer?.Stop();
            StopAutoDetectInternal();

            midiIn?.Stop();
            midiIn?.Dispose();
            CloseMidiOutDevice();
            StopAnalyzerServiceProcess();
            base.OnClosing(e);
        }

        private void InitTimer()
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += Timer_Tick;
            timer.Start();
        }

        private void InitAutoDetectTimer()
        {
            autoDetectTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AutoDetectIntervalMs) };
            autoDetectTimer.Tick += AutoDetectTimer_Tick;
        }

        private void InitMidiSendTimer()
        {
            midiSendTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(MidiSendIntervalSeconds) };
            midiSendTimer.Tick += MidiSendTimer_Tick;
        }

        private void InitTonePauseTimer()
        {
            tonePauseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            tonePauseTimer.Tick += TonePauseTimer_Tick;
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            timerSeconds++;
            if (timerSeconds > 99) timerSeconds = 0;
            TxtTimer.Text = $"T {timerSeconds:D2}:{timerSeconds % 60:D2}";
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshMidiDevices();
            LoadSavedSettings();
            SyncWithCubase();

            Dispatcher.BeginInvoke(new Action(() =>
            {
                SyncEffectStatesToCubase("Startup sync");
                if (!isAutoDetectRunning)
                {
                    StartAutoDetect();
                }
            }), DispatcherPriority.Background);
        }

        private void SyncWithCubase()
        {
            UpdateBeatPitch(0.0);
        }

        private void RefreshMidiDevices()
        {
            cbMidiInput.Items.Clear();
            cbMidiOutput.Items.Clear();
            midiOutputDeviceIds.Clear();

            if (midiIn != null) { midiIn.Stop(); midiIn.Dispose(); midiIn = null; }
            CloseMidiOutDevice();

            for (int i = 0; i < MidiIn.NumberOfDevices; i++) cbMidiInput.Items.Add(MidiIn.DeviceInfo(i).ProductName);
            uint outCount = midiOutGetNumDevs();
            for (uint i = 0; i < outCount; i++)
            {
                cbMidiOutput.Items.Add(GetMidiOutDeviceName(i));
                midiOutputDeviceIds.Add(i);
            }

            if (cbMidiInput.Items.Count > 0) cbMidiInput.SelectedIndex = 0;
            if (cbMidiOutput.Items.Count > 0) cbMidiOutput.SelectedIndex = 0;
        }

        private void InitMidiIn(int id)
        {
            try
            {
                midiIn?.Stop();
                midiIn?.Dispose();
                midiIn = new MidiIn(id);
                midiIn.MessageReceived += OnMidiEventReceived;
                midiIn.Start();
            }
            catch
            {
                MessageBox.Show("Midi input is busy.");
            }
        }

        private void InitMidiOut(int id)
        {
            try
            {
                CloseMidiOutDevice();
                if (id < 0 || id >= midiOutputDeviceIds.Count)
                {
                    return;
                }

                uint deviceId = midiOutputDeviceIds[id];
                uint result = midiOutOpen(out IntPtr handle, deviceId, IntPtr.Zero, IntPtr.Zero, 0);
                if (result != MMSYSERR_NOERROR || handle == IntPtr.Zero)
                {
                    throw new InvalidOperationException($"winmm open failed ({result})");
                }

                midiOutHandle = handle;
                SendMidiCC(90, 0, 1, "Init");
                UpdateBeatPitch(_currentPitchValue);
                SyncEffectStatesToCubase("Output sync");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Midi output error: " + ex.Message);
            }
        }

        private static string GetMidiOutDeviceName(uint deviceId)
        {
            uint result = midiOutGetDevCaps(deviceId, out MIDIOUTCAPS caps, (uint)Marshal.SizeOf<MIDIOUTCAPS>());
            if (result == MMSYSERR_NOERROR && !string.IsNullOrWhiteSpace(caps.szPname))
            {
                return caps.szPname;
            }

            return $"MIDI Out {deviceId}";
        }

        private bool IsMidiOutputOpen() => midiOutHandle != IntPtr.Zero;

        private void CloseMidiOutDevice()
        {
            if (midiOutHandle == IntPtr.Zero) return;

            try { midiOutReset(midiOutHandle); } catch { }
            try { midiOutClose(midiOutHandle); } catch { }
            midiOutHandle = IntPtr.Zero;
        }
        private void cbMidiInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cbMidiInput.SelectedIndex >= 0) InitMidiIn(cbMidiInput.SelectedIndex);
        }

        private void cbMidiOutput_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cbMidiOutput.SelectedIndex >= 0) InitMidiOut(cbMidiOutput.SelectedIndex);
        }

        private void OnMidiEventReceived(object? sender, MidiInMessageEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                if (e.MidiEvent is ControlChangeEvent cc)
                {
                    Title = $"CC {cc.Controller} = {cc.ControllerValue}";
                    UpdateCubaseSnapshotFromIncomingCc(cc);
                }
            });
        }

        private void SendMidiCC(int cc, int value, int channel = 1, string source = "")
        {
            if (!IsMidiOutputOpen()) return;
            cc = Math.Clamp(cc, 0, 127);
            value = Math.Clamp(value, 0, 127);
            int ch = Math.Clamp(channel, 1, 16) - 1;
            uint message = (uint)(0xB0 | ch) | ((uint)cc << 8) | ((uint)value << 16);
            uint result = midiOutShortMsg(midiOutHandle, message);
            if (result != MMSYSERR_NOERROR) return;
            AppendMidiMonitorPacket(channel, cc, value, source);
        }

        private void InitDesktopMidiLog()
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                midiDesktopLogPath = Path.Combine(desktop, $"AutoTuneTool_MidiMonitor_{stamp}.txt");

                string header =
                    $"AutoTuneTool MIDI monitor log{Environment.NewLine}" +
                    $"Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                    $"Format: HH:mm:ss.fff CHn CCx=vvv mapping | source{Environment.NewLine}" +
                    $"{new string('-', 64)}{Environment.NewLine}";
                File.WriteAllText(midiDesktopLogPath, header);
            }
            catch
            {
                midiDesktopLogPath = null;
            }
        }

        private void AppendDesktopMidiLog(string line)
        {
            if (string.IsNullOrWhiteSpace(midiDesktopLogPath)) return;

            try
            {
                lock (midiDesktopLogLock)
                {
                    File.AppendAllText(midiDesktopLogPath, line + Environment.NewLine);
                }
            }
            catch
            {
            }
        }

        private void InitSongLibrary()
        {
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string dir = Path.Combine(appData, "AutoTuneTool");
                Directory.CreateDirectory(dir);
                songLibraryPath = Path.Combine(dir, "song_library.json");
                LoadSongLibraryFromDisk();
            }
            catch
            {
                songLibraryPath = null;
            }
        }

        private void LoadSongLibraryFromDisk()
        {
            savedSongsByVideoId.Clear();
            savedVideoIdByUrl.Clear();
            if (string.IsNullOrWhiteSpace(songLibraryPath) || !File.Exists(songLibraryPath))
            {
                return;
            }

            try
            {
                string json = File.ReadAllText(songLibraryPath);
                SongLibraryStore? store = JsonSerializer.Deserialize<SongLibraryStore>(json);
                if (store?.Songs == null) return;

                foreach (SavedSongEntry item in store.Songs)
                {
                    if (string.IsNullOrWhiteSpace(item.VideoId)) continue;
                    item.KeyIndex = Math.Clamp(item.KeyIndex, 0, 11);
                    item.ScaleIndex = Math.Clamp(item.ScaleIndex, 0, ScaleDefinitions.Length - 1);
                    item.Bpm = Math.Clamp(item.Bpm, 0, 300);
                    item.YoutubeLinks ??= new List<string>();
                    bool needsLegacyKeyFallback =
                        !item.HasExplicitKeyCc &&
                        item.KeyCcValue == 0 &&
                        item.KeyIndex != 0;
                    item.KeyCcValue = (item.KeyCcValue < 0 || item.KeyCcValue > 127 || needsLegacyKeyFallback)
                        ? KeyToMidiValue(item.KeyIndex)
                        : item.KeyCcValue;
                    int chromaticIndex = GetScaleIndexByName("Chromatic");
                    bool looksChromatic =
                        item.ScaleIndex == chromaticIndex ||
                        string.Equals(
                            NormalizeScaleNameForCcMap(item.ScaleName),
                            "Chromatic",
                            StringComparison.OrdinalIgnoreCase);
                    bool needsLegacyScaleFallback =
                        !item.HasExplicitScaleCc &&
                        item.ScaleCcValue == 0 &&
                        !looksChromatic;
                    item.ScaleCcValue = (item.ScaleCcValue < 0 || item.ScaleCcValue > 127 || needsLegacyScaleFallback)
                        ? ScaleToMidiValue(item.ScaleIndex)
                        : item.ScaleCcValue;
                    if (string.IsNullOrWhiteSpace(item.KeyName))
                    {
                        item.KeyName = ResolveKeyNameFromCcValue(item.KeyCcValue);
                    }
                    if (string.IsNullOrWhiteSpace(item.ScaleName))
                    {
                        item.ScaleName = ResolveScaleNameFromCcValue(item.ScaleCcValue);
                    }

                    AddSavedSongLink(item, item.YoutubeUrl);
                    if (item.YoutubeLinks.Count == 0)
                    {
                        item.YoutubeLinks.Add($"https://www.youtube.com/watch?v={item.VideoId}");
                    }
                    item.YoutubeUrl = item.YoutubeLinks[0];
                    savedSongsByVideoId[item.VideoId] = item;
                }

                RebuildSavedSongUrlIndex();
            }
            catch
            {
            }
        }

        private bool SaveSongLibraryToDisk(out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(songLibraryPath))
            {
                error = "song library path is empty";
                return false;
            }

            try
            {
                SongLibraryStore store = new()
                {
                    Songs = savedSongsByVideoId.Values
                        .OrderByDescending(x => x.SavedAtUtc)
                        .ToList()
                };
                string json = JsonSerializer.Serialize(store, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                File.WriteAllText(songLibraryPath, json);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private void RebuildSavedSongUrlIndex()
        {
            savedVideoIdByUrl.Clear();
            foreach (SavedSongEntry item in savedSongsByVideoId.Values)
            {
                if (string.IsNullOrWhiteSpace(item.VideoId)) continue;
                item.YoutubeLinks ??= new List<string>();

                if (!string.IsNullOrWhiteSpace(item.YoutubeUrl))
                {
                    AddSavedSongLink(item, item.YoutubeUrl);
                }

                for (int i = 0; i < item.YoutubeLinks.Count; i++)
                {
                    string link = item.YoutubeLinks[i];
                    if (TryExtractYouTubeVideoIdFromText(link, out string parsedVideoId, out string normalized))
                    {
                        if (!string.Equals(parsedVideoId, item.VideoId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        string key = NormalizeYoutubeUrlKey(normalized);
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            savedVideoIdByUrl[key] = item.VideoId;
                        }
                    }
                    else
                    {
                        string key = NormalizeYoutubeUrlKey(link);
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            savedVideoIdByUrl[key] = item.VideoId;
                        }
                    }
                }

                if (item.YoutubeLinks.Count > 0)
                {
                    item.YoutubeUrl = item.YoutubeLinks[0];
                }
            }
        }

        private static bool AddSavedSongLink(SavedSongEntry entry, string? link)
        {
            if (entry == null || string.IsNullOrWhiteSpace(link)) return false;

            string normalizedLink = link.Trim();
            if (TryExtractYouTubeVideoIdFromText(normalizedLink, out _, out string normalized))
            {
                normalizedLink = normalized;
            }

            if (entry.YoutubeLinks.Any(x => string.Equals(x, normalizedLink, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            entry.YoutubeLinks.Insert(0, normalizedLink);
            if (entry.YoutubeLinks.Count > 10)
            {
                entry.YoutubeLinks.RemoveRange(10, entry.YoutubeLinks.Count - 10);
            }

            return true;
        }

        private static string NormalizeYoutubeUrlKey(string url)
        {
            return string.IsNullOrWhiteSpace(url) ? "" : url.Trim();
        }

        private bool TryFindSavedSong(string videoId, string normalizedUrl, out SavedSongEntry? saved, out string matchedVideoId)
        {
            saved = null;
            matchedVideoId = "";

            if (!string.IsNullOrWhiteSpace(videoId) &&
                savedSongsByVideoId.TryGetValue(videoId, out saved))
            {
                matchedVideoId = videoId;
                return true;
            }

            string urlKey = NormalizeYoutubeUrlKey(normalizedUrl);
            if (!string.IsNullOrWhiteSpace(urlKey) &&
                savedVideoIdByUrl.TryGetValue(urlKey, out string? mappedVideoId) &&
                !string.IsNullOrWhiteSpace(mappedVideoId) &&
                savedSongsByVideoId.TryGetValue(mappedVideoId, out saved))
            {
                matchedVideoId = mappedVideoId;
                return true;
            }

            return false;
        }

        private bool TryGetYoutubeLinkFromClipboard(out string videoId, out string normalizedUrl)
        {
            videoId = "";
            normalizedUrl = "";
            try
            {
                if (!Clipboard.ContainsText()) return false;
                string text = Clipboard.GetText();
                return TryExtractYouTubeVideoIdFromText(text, out videoId, out normalizedUrl);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryExtractYouTubeVideoIdFromText(string text, out string videoId, out string normalizedUrl)
        {
            videoId = "";
            normalizedUrl = "";
            if (string.IsNullOrWhiteSpace(text)) return false;

            string raw = text.Trim();
            if (TryExtractYouTubeVideoIdFromUrl(raw, out videoId, out normalizedUrl))
            {
                return true;
            }

            MatchCollection matches = Regex.Matches(raw, @"https?://[^\s]+", RegexOptions.IgnoreCase);
            for (int i = 0; i < matches.Count; i++)
            {
                if (TryExtractYouTubeVideoIdFromUrl(matches[i].Value, out videoId, out normalizedUrl))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryExtractYouTubeVideoIdFromUrl(string rawUrl, out string videoId, out string normalizedUrl)
        {
            videoId = "";
            normalizedUrl = "";
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;

            string trimmed = rawUrl.Trim().Trim('"', '\'', '<', '>', '(', ')', '[', ']');
            while (trimmed.EndsWith(".") || trimmed.EndsWith(",") || trimmed.EndsWith(";"))
            {
                trimmed = trimmed[..^1];
            }

            string candidate = trimmed;
            if (candidate.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                if (candidate.StartsWith("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith("www.youtube.com", StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith("m.youtube.com", StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith("youtu.be", StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith("www.youtu.be", StringComparison.OrdinalIgnoreCase))
                {
                    candidate = "https://" + candidate;
                }
            }

            if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri))
            {
                return false;
            }

            string host = uri.Host.ToLowerInvariant();
            string path = uri.AbsolutePath.Trim('/');
            string? id = null;

            if (host == "youtu.be" || host.EndsWith(".youtu.be"))
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    id = path.Split('/')[0];
                }
            }
            else if (host.Contains("youtube.com"))
            {
                if (path.Equals("watch", StringComparison.OrdinalIgnoreCase))
                {
                    id = GetQueryValue(uri.Query, "v");
                }
                else if (path.StartsWith("shorts/", StringComparison.OrdinalIgnoreCase) ||
                         path.StartsWith("live/", StringComparison.OrdinalIgnoreCase) ||
                         path.StartsWith("embed/", StringComparison.OrdinalIgnoreCase) ||
                         path.StartsWith("v/", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        id = parts[1];
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(id)) return false;
            id = id.Trim();

            if (!Regex.IsMatch(id, "^[A-Za-z0-9_-]{6,20}$"))
            {
                return false;
            }

            videoId = id;
            normalizedUrl = $"https://www.youtube.com/watch?v={videoId}";
            return true;
        }

        private static bool TryGetYoutubeSongTitleFromBrowser(out string songTitle)
        {
            songTitle = "";

            string activeTitle = GetWindowTitle(GetForegroundWindow());
            if (TryParseYoutubeSongTitle(activeTitle, out songTitle))
            {
                return true;
            }

            foreach (string processName in BrowserProcessNames)
            {
                Process[] processes;
                try
                {
                    processes = Process.GetProcessesByName(processName);
                }
                catch
                {
                    continue;
                }

                for (int i = 0; i < processes.Length; i++)
                {
                    string title = "";
                    try
                    {
                        title = processes[i].MainWindowTitle;
                    }
                    catch
                    {
                        continue;
                    }

                    if (TryParseYoutubeSongTitle(title, out songTitle))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool TryGetYoutubeContextForSave(out string videoId, out string normalizedUrl, out string songTitle, out string source)
        {
            videoId = "";
            normalizedUrl = "";
            songTitle = "";
            source = "";

            bool browserYoutubeOpen = IsAnyYoutubeWindowOpen();

            // 1) Prefer active browser URL if available to avoid stale cache/clipboard.
            if (browserYoutubeOpen &&
                TryGetYoutubeLinkFromOpenBrowser(out videoId, out normalizedUrl, out songTitle))
            {
                source = "Browser";
                return true;
            }

            // 2) Current resolved runtime cache.
            if (!string.IsNullOrWhiteSpace(lastResolvedYoutubeVideoId) &&
                !string.IsNullOrWhiteSpace(lastResolvedYoutubeUrl))
            {
                videoId = lastResolvedYoutubeVideoId;
                normalizedUrl = lastResolvedYoutubeUrl;
                TryGetYoutubeSongTitleFromBrowser(out songTitle);
                source = "Cached";
                return true;
            }

            // 3) Clipboard fallback.
            if (TryGetYoutubeLinkFromClipboard(out videoId, out normalizedUrl))
            {
                source = "Clipboard";
                TryGetYoutubeSongTitleFromBrowser(out songTitle);
                return true;
            }

            // 4) Final browser retry when process title check said not open but URL still resolvable.
            if (!browserYoutubeOpen &&
                TryGetYoutubeLinkFromOpenBrowser(out videoId, out normalizedUrl, out songTitle))
            {
                source = "Browser";
                return true;
            }

            return false;
        }

        private bool TryGetYoutubeLinkFromOpenBrowser(out string videoId, out string normalizedUrl, out string songTitle)
        {
            videoId = "";
            normalizedUrl = "";
            songTitle = "";

            List<IntPtr> handles = new();
            HashSet<IntPtr> unique = new();
            static void AddHandle(List<IntPtr> list, HashSet<IntPtr> set, IntPtr handle)
            {
                if (handle == IntPtr.Zero) return;
                if (set.Add(handle))
                {
                    list.Add(handle);
                }
            }

            IntPtr foreground = GetForegroundWindow();
            AddHandle(handles, unique, foreground);
            string foregroundTitle = GetWindowTitle(foreground);
            bool foregroundLooksYoutube = foreground != IntPtr.Zero &&
                foregroundTitle.IndexOf("YouTube", StringComparison.OrdinalIgnoreCase) >= 0;

            if (foregroundLooksYoutube)
            {
                if (TryReadYoutubeUrlFromBrowserWindow(foreground, out string fgUrl) &&
                    TryExtractYouTubeVideoIdFromText(fgUrl, out string fgVideoId, out string fgNormalizedUrl))
                {
                    videoId = fgVideoId;
                    normalizedUrl = fgNormalizedUrl;
                    if (!TryParseYoutubeSongTitle(foregroundTitle, out songTitle))
                    {
                        songTitle = "";
                    }
                    return true;
                }

                // Foreground is YouTube but URL not resolved yet; avoid taking stale URL from background window.
                return false;
            }

            for (int i = 0; i < BrowserProcessNames.Length; i++)
            {
                Process[] processes;
                try
                {
                    processes = Process.GetProcessesByName(BrowserProcessNames[i]);
                }
                catch
                {
                    continue;
                }

                for (int j = 0; j < processes.Length; j++)
                {
                    try
                    {
                        IntPtr handle = processes[j].MainWindowHandle;
                        AddHandle(handles, unique, handle);
                    }
                    catch
                    {
                    }
                }
            }

            string bestVideoId = "";
            string bestUrl = "";
            string bestTitle = "";
            int bestScore = int.MinValue;

            foreach (IntPtr handle in handles)
            {
                if (!TryReadYoutubeUrlFromBrowserWindow(handle, out string candidateUrl))
                {
                    continue;
                }

                if (!TryExtractYouTubeVideoIdFromText(candidateUrl, out string candidateVideoId, out string candidateNormalizedUrl))
                {
                    continue;
                }

                string title = GetWindowTitle(handle);
                _ = TryParseYoutubeSongTitle(title, out string parsedTitle);

                int score = 0;
                if (handle == foreground) score += 100;
                if (title.IndexOf("YouTube", StringComparison.OrdinalIgnoreCase) >= 0) score += 35;
                if (candidateUrl.IndexOf("watch?v=", StringComparison.OrdinalIgnoreCase) >= 0) score += 24;
                if (candidateUrl.IndexOf("youtu.be/", StringComparison.OrdinalIgnoreCase) >= 0) score += 18;
                if (candidateUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    candidateUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                {
                    score += 10;
                }
                if (!string.IsNullOrWhiteSpace(parsedTitle)) score += 8;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestVideoId = candidateVideoId;
                    bestUrl = candidateNormalizedUrl;
                    bestTitle = parsedTitle;
                }
            }

            if (bestScore == int.MinValue)
            {
                return false;
            }

            videoId = bestVideoId;
            normalizedUrl = bestUrl;
            songTitle = bestTitle;
            return true;
        }

        private static string SanitizeSongTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return "";

            StringBuilder sb = new(title.Length);
            bool prevSpace = false;
            for (int i = 0; i < title.Length; i++)
            {
                char c = title[i];
                if (char.IsControl(c))
                {
                    c = ' ';
                }

                bool isSpace = char.IsWhiteSpace(c);
                if (isSpace)
                {
                    if (!prevSpace)
                    {
                        sb.Append(' ');
                    }
                    prevSpace = true;
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
            }

            string sanitized = sb.ToString().Trim();
            if (sanitized.Length > 180)
            {
                sanitized = sanitized[..180].Trim();
            }
            return sanitized;
        }

        private static bool TryReadYoutubeUrlFromBrowserWindow(IntPtr windowHandle, out string url)
        {
            url = "";
            if (windowHandle == IntPtr.Zero) return false;

            try
            {
                AutomationElement root = AutomationElement.FromHandle(windowHandle);
                if (root == null) return false;

                Queue<(AutomationElement Node, int Depth)> queue = new();
                queue.Enqueue((root, 0));
                const int maxDepth = 7;
                const int maxVisited = 420;
                const int maxChildrenPerNode = 50;

                int visited = 0;
                string bestCandidate = "";
                int bestScore = int.MinValue;
                while (queue.Count > 0 && visited < maxVisited)
                {
                    (AutomationElement node, int depth) = queue.Dequeue();
                    visited++;

                    string candidate = "";
                    ControlType? nodeType = null;
                    try
                    {
                        nodeType = node.Current.ControlType;
                        bool candidateType =
                            nodeType == ControlType.Edit ||
                            nodeType == ControlType.Document ||
                            nodeType == ControlType.ComboBox;
                        if (candidateType &&
                            node.TryGetCurrentPattern(ValuePattern.Pattern, out object? patternObj) &&
                            patternObj is ValuePattern valuePattern)
                        {
                            candidate = valuePattern.Current.Value;
                        }

                        if (string.IsNullOrWhiteSpace(candidate))
                        {
                            candidate = node.Current.Name;
                        }
                    }
                    catch
                    {
                    }

                    if (!string.IsNullOrWhiteSpace(candidate) &&
                        (candidate.IndexOf("youtube.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         candidate.IndexOf("youtu.be", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        int score = 0;
                        if (candidate.IndexOf("watch?v=", StringComparison.OrdinalIgnoreCase) >= 0) score += 35;
                        if (candidate.IndexOf("youtu.be/", StringComparison.OrdinalIgnoreCase) >= 0) score += 28;
                        if (candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                            candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                        {
                            score += 16;
                        }
                        if (candidate.StartsWith("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            candidate.StartsWith("www.youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            candidate.StartsWith("m.youtube.com", StringComparison.OrdinalIgnoreCase))
                        {
                            score += 12;
                        }
                        if (candidate.IndexOf("&list=", StringComparison.OrdinalIgnoreCase) >= 0) score += 2;

                        try
                        {
                            string automationId = node.Current.AutomationId ?? "";
                            string name = node.Current.Name ?? "";
                            if (automationId.IndexOf("address", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                automationId.IndexOf("omnibox", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                score += 18;
                            }
                            if (name.IndexOf("address", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                name.IndexOf("search", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                score += 6;
                            }
                        }
                        catch
                        {
                        }

                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestCandidate = candidate.Trim();
                        }
                    }

                    if (depth < maxDepth)
                    {
                        try
                        {
                            TreeWalker walker = TreeWalker.ControlViewWalker;
                            AutomationElement? child = walker.GetFirstChild(node);
                            int childCount = 0;
                            while (child != null && childCount < maxChildrenPerNode && visited + queue.Count < maxVisited)
                            {
                                queue.Enqueue((child, depth + 1));
                                childCount++;
                                child = walker.GetNextSibling(child);
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(bestCandidate))
                {
                    url = bestCandidate;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryParseYoutubeSongTitle(string windowTitle, out string songTitle)
        {
            songTitle = "";
            if (string.IsNullOrWhiteSpace(windowTitle)) return false;

            string title = windowTitle.Trim();
            if (title.IndexOf("YouTube", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            string[] splitTokens =
            {
                " - YouTube",
                " - Youtube",
                " - YouTube Music",
                " - Google Chrome",
                " - Microsoft Edge",
                " - Mozilla Firefox",
                " - Opera",
                " - Brave"
            };

            for (int i = 0; i < splitTokens.Length; i++)
            {
                int idx = title.IndexOf(splitTokens[i], StringComparison.OrdinalIgnoreCase);
                if (idx > 0)
                {
                    title = title[..idx].Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(title)) return false;
            if (title.StartsWith("YouTube", StringComparison.OrdinalIgnoreCase)) return false;
            songTitle = title;
            return true;
        }

        private static string GetWindowTitle(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return "";
            StringBuilder sb = new(512);
            _ = GetWindowText(handle, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string? GetQueryValue(string query, string key)
        {
            if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(key)) return null;
            string trimmed = query.StartsWith("?") ? query[1..] : query;
            string[] pairs = trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < pairs.Length; i++)
            {
                string[] kv = pairs[i].Split('=', 2);
                if (kv.Length == 0) continue;
                string k = Uri.UnescapeDataString(kv[0]);
                if (!string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) continue;
                if (kv.Length == 1) return "";
                return Uri.UnescapeDataString(kv[1]);
            }
            return null;
        }

        private bool TryResolveCurrentYoutubeLink(out string videoId, out string normalizedUrl)
        {
            videoId = "";
            normalizedUrl = "";

            bool shouldProbeBrowserNow =
                (DateTime.UtcNow - lastYoutubeBrowserResolveUtc).TotalMilliseconds >= YoutubeBrowserResolveIntervalMs ||
                string.IsNullOrWhiteSpace(lastYoutubeBrowserVideoId) ||
                string.IsNullOrWhiteSpace(lastYoutubeBrowserUrl);

            if (shouldProbeBrowserNow)
            {
                if (TryGetYoutubeLinkFromOpenBrowser(out string probedVideoId, out string probedUrl, out _))
                {
                    lastYoutubeBrowserResolveUtc = DateTime.UtcNow;
                    lastYoutubeBrowserVideoId = probedVideoId;
                    lastYoutubeBrowserUrl = probedUrl;
                    videoId = probedVideoId;
                    normalizedUrl = probedUrl;
                    return true;
                }

                lastYoutubeBrowserResolveUtc = DateTime.UtcNow;
            }
            else if (!string.IsNullOrWhiteSpace(lastYoutubeBrowserVideoId) &&
                     !string.IsNullOrWhiteSpace(lastYoutubeBrowserUrl))
            {
                videoId = lastYoutubeBrowserVideoId;
                normalizedUrl = lastYoutubeBrowserUrl;
                return true;
            }

            // Clipboard is fallback only when no YouTube browser window is open
            // to avoid using stale copied URL while user is browsing another song.
            if (!IsAnyYoutubeWindowOpen() &&
                TryGetYoutubeLinkFromClipboard(out string clipVideoId, out string clipUrl))
            {
                videoId = clipVideoId;
                normalizedUrl = clipUrl;
                return true;
            }

            return false;
        }

        private bool TryApplySavedSongFromClipboard()
        {
            if (savedSongsByVideoId.Count == 0 && !useSavedCcOverride)
            {
                return false;
            }

            if ((DateTime.UtcNow - lastYoutubeScanUtc).TotalMilliseconds < YoutubeScanIntervalMs)
            {
                return false;
            }

            lastYoutubeScanUtc = DateTime.UtcNow;
            if (!TryResolveCurrentYoutubeLink(out string videoId, out string normalizedUrl))
            {
                youtubeResolveMissCount++;
                if (youtubeResolveMissCount >= 3)
                {
                    DeactivateSavedOverrideIfActive(
                        "Khong xac dinh duoc link YouTube hien tai, chuyen ve phan tich realtime.",
                        clearDetectionWhenSavedResult: true);
                }
                return false;
            }

            youtubeResolveMissCount = 0;
            lastResolvedYoutubeVideoId = videoId;
            lastResolvedYoutubeUrl = normalizedUrl;

            if (!TryFindSavedSong(videoId, normalizedUrl, out SavedSongEntry? saved, out string matchedVideoId))
            {
                if (useSavedCcOverride &&
                    !string.IsNullOrWhiteSpace(lastAppliedSavedVideoId) &&
                    !string.Equals(lastAppliedSavedVideoId, videoId, StringComparison.Ordinal))
                {
                    // Song changed and there is no saved profile for new video -> return to realtime analyzer.
                    DeactivateSavedOverrideIfActive(
                        $"YouTube {videoId}: chua luu key/scale, chuyen sang phan tich realtime...",
                        clearDetectionWhenSavedResult: true);
                }

                if (!string.Equals(lastNotFoundVideoId, videoId, StringComparison.Ordinal))
                {
                    lastNotFoundVideoId = videoId;
                    UpdateFooterStatus($"YouTube {videoId}: chua luu key/scale, dang phan tich realtime...");
                }
                return false;
            }

            lastNotFoundVideoId = null;
            if (string.IsNullOrWhiteSpace(matchedVideoId))
            {
                matchedVideoId = videoId;
            }
            bool linkAdded = AddSavedSongLink(saved!, normalizedUrl);
            string currentPrimaryUrl = saved!.YoutubeLinks.FirstOrDefault() ?? normalizedUrl;
            bool primaryUrlChanged = !string.Equals(saved.YoutubeUrl, currentPrimaryUrl, StringComparison.OrdinalIgnoreCase);
            if (linkAdded || primaryUrlChanged)
            {
                saved.YoutubeUrl = currentPrimaryUrl;
                savedSongsByVideoId[matchedVideoId] = saved;
                RebuildSavedSongUrlIndex();
            }

            int keyCcValue = Math.Clamp(saved.KeyCcValue, 0, 127);
            int scaleCcValue = Math.Clamp(saved.ScaleCcValue, 0, 127);
            string keyName = string.IsNullOrWhiteSpace(saved.KeyName) ? ResolveKeyNameFromCcValue(keyCcValue) : saved.KeyName;
            string scaleName = string.IsNullOrWhiteSpace(saved.ScaleName) ? ResolveScaleNameFromCcValue(scaleCcValue) : saved.ScaleName;
            int keyIndex = GetNoteIndexByName(keyName);
            if (keyIndex < 0) keyIndex = FindClosestCcIndex(AutoTuneKeyCcValues, keyCcValue);
            keyIndex = Math.Clamp(keyIndex, 0, 11);

            int scaleIndex = GetScaleIndexByName(scaleName);
            if (scaleIndex < 0)
            {
                scaleIndex = GetScaleIndexByName(ResolveScaleNameFromCcValue(scaleCcValue));
            }
            if (scaleIndex < 0)
            {
                scaleIndex = GetScaleIndexByName("Chromatic");
                if (scaleIndex < 0) scaleIndex = 2;
            }

            bool sameAsCurrent = hasDetectionResult &&
                                 lastDetectedKeyIndex == keyIndex &&
                                 lastDetectedScaleIndex == scaleIndex &&
                                 lastDetectedTempo == saved.Bpm &&
                                 useSavedCcOverride &&
                                 savedOverrideKeyCcValue == keyCcValue &&
                                 savedOverrideScaleCcValue == scaleCcValue;

            if (!sameAsCurrent)
            {
                lastAnalyzerSource = "Saved Song";
                ApplyDetectionResult(saved.Bpm, keyIndex, scaleIndex, 0.99);
                UpdateStatusDisplay($"{keyName} {scaleName.ToUpperInvariant()} | {saved.Bpm} BPM");
            }

            bool wasUsingSavedOverride = useSavedCcOverride;
            int prevSavedKeyCc = savedOverrideKeyCcValue;
            int prevSavedScaleCc = savedOverrideScaleCcValue;
            string? prevAppliedSavedVideoId = lastAppliedSavedVideoId;

            useSavedCcOverride = true;
            savedOverrideKeyCcValue = keyCcValue;
            savedOverrideScaleCcValue = scaleCcValue;
            savedOverrideKeyName = keyName;
            savedOverrideScaleName = scaleName;

            bool savedPayloadChanged =
                !wasUsingSavedOverride ||
                prevSavedKeyCc != keyCcValue ||
                prevSavedScaleCc != scaleCcValue ||
                !string.Equals(prevAppliedSavedVideoId, matchedVideoId, StringComparison.Ordinal);

            if (savedPayloadChanged && IsMidiOutputOpen())
            {
                SendDetectedToCubase(keyIndex, scaleIndex, force: true);
                nextAutoSendAtUtc = DateTime.UtcNow.AddSeconds(MidiSendIntervalSeconds);
                UpdateSendCycleStatus($"Gui key/scale sau {MidiSendIntervalSeconds}s");
            }

            if (!string.Equals(lastAppliedSavedVideoId, matchedVideoId, StringComparison.Ordinal))
            {
                lastAppliedSavedVideoId = matchedVideoId;
                string title = string.IsNullOrWhiteSpace(saved.SongTitle) ? videoId : saved.SongTitle;
                UpdateFooterStatus($"Loaded saved: {title} | {keyName} {scaleName} | {saved.Bpm} BPM");
            }

            return true;
        }

        private void DeactivateSavedOverrideIfActive(string statusText, bool clearDetectionWhenSavedResult)
        {
            bool hadSavedOverride = useSavedCcOverride;
            bool detectionFromSaved = string.Equals(lastAnalyzerSource, "Saved Song", StringComparison.OrdinalIgnoreCase);

            if (!hadSavedOverride && !(clearDetectionWhenSavedResult && detectionFromSaved))
            {
                return;
            }

            useSavedCcOverride = false;
            savedOverrideKeyCcValue = 0;
            savedOverrideScaleCcValue = 0;
            savedOverrideKeyName = "";
            savedOverrideScaleName = "";
            lastAppliedSavedVideoId = null;

            if (clearDetectionWhenSavedResult && detectionFromSaved)
            {
                hasDetectionResult = false;
                lastDetectedTempo = 0;
                detectionHistory.Clear();
                UpdateStatusSourceBadge("SCAN");
                UpdateSendCycleStatus("Cho ket qua de gui (5s)");
            }

            if (!string.IsNullOrWhiteSpace(statusText))
            {
                UpdateFooterStatus(statusText);
            }
        }

        private static bool IsAnyYoutubeWindowOpen()
        {
            string foregroundTitle = GetWindowTitle(GetForegroundWindow());
            if (foregroundTitle.IndexOf("YouTube", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            foreach (string processName in BrowserProcessNames)
            {
                Process[] processes;
                try
                {
                    processes = Process.GetProcessesByName(processName);
                }
                catch
                {
                    continue;
                }

                for (int i = 0; i < processes.Length; i++)
                {
                    string title = "";
                    try
                    {
                        title = processes[i].MainWindowTitle;
                    }
                    catch
                    {
                        continue;
                    }

                    if (title.IndexOf("YouTube", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private void AppendMidiMonitorPacket(int channel, int cc, int value, string source)
        {
            if (channel != CubaseKeyScaleChannel) return;
            if (cc != CubaseKeyCc && cc != CubaseScaleCc) return;

            string stamp = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            string mapped = cc == CubaseKeyCc
                ? $"key={ResolveKeyNameFromCcValue(value)}"
                : $"scale={ResolveScaleNameFromCcValue(value)}";
            string suffix = string.IsNullOrWhiteSpace(source) ? "" : $" | {source}";
            string line = $"{stamp} CH{channel} CC{cc}={value:000} {mapped}{suffix}";

            AppendDesktopMidiLog(line);
        }

        private string ResolveKeyNameFromCcValue(int ccValue)
        {
            int idx = FindClosestCcIndex(AutoTuneKeyCcValues, ccValue);
            if (idx < 0 || idx >= NoteNames.Length) return "?";
            return NoteNames[idx];
        }

        private string ResolveScaleNameFromCcValue(int ccValue)
        {
            if (UseFixedAutoTune15ScaleMap)
            {
                if (ccValue <= 4) return "Chromatic";

                (string Name, int CcValue) best = AutoTune15ScaleCcMap[0];
                int bestDistance = int.MaxValue;
                for (int i = 0; i < AutoTune15ScaleCcMap.Length; i++)
                {
                    int distance = Math.Abs(AutoTune15ScaleCcMap[i].CcValue - ccValue);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = AutoTune15ScaleCcMap[i];
                    }
                }
                return best.Name;
            }

            int idx = FindClosestCcIndex(AutoTuneScaleCcValues, ccValue);
            if (idx < 0 || idx >= ScaleDefinitions.Length) return "?";
            return ScaleDefinitions[idx].Name;
        }

        private void UpdateCubaseSnapshotFromIncomingCc(ControlChangeEvent cc)
        {
            int channel = NormalizeIncomingMidiChannel(cc.Channel);
            if (channel != CubaseKeyScaleChannel) return;

            int controller = (int)cc.Controller;
            int value = cc.ControllerValue;
            if (controller != CubaseKeyCc && controller != CubaseScaleCc) return;

            lock (cubaseSnapshotLock)
            {
                if (controller == CubaseKeyCc)
                {
                    cubaseSnapshotKeyCcValue = value;
                    cubaseSnapshotKeyName = ResolveKeyNameFromCcValue(value);
                }
                else if (controller == CubaseScaleCc)
                {
                    cubaseSnapshotScaleCcValue = value;
                    cubaseSnapshotScaleName = ResolveScaleNameFromCcValue(value);
                }

                cubaseSnapshotUpdatedUtc = DateTime.UtcNow;
            }
        }

        private static int NormalizeIncomingMidiChannel(int channel)
        {
            if (channel >= 1 && channel <= 16) return channel;
            if (channel >= 0 && channel <= 15) return channel + 1;
            return channel;
        }

        private bool TryGetCubaseKeyScaleSnapshot(out int keyCcValue, out int scaleCcValue, out string keyName, out string scaleName)
        {
            keyCcValue = 0;
            scaleCcValue = 0;
            keyName = "";
            scaleName = "";

            lock (cubaseSnapshotLock)
            {
                if (cubaseSnapshotKeyCcValue is not int k || cubaseSnapshotScaleCcValue is not int s)
                {
                    return false;
                }

                if ((DateTime.UtcNow - cubaseSnapshotUpdatedUtc).TotalSeconds > CubaseSnapshotValidSeconds)
                {
                    return false;
                }

                keyCcValue = Math.Clamp(k, 0, 127);
                scaleCcValue = Math.Clamp(s, 0, 127);
                keyName = string.IsNullOrWhiteSpace(cubaseSnapshotKeyName) ? ResolveKeyNameFromCcValue(keyCcValue) : cubaseSnapshotKeyName!;
                scaleName = string.IsNullOrWhiteSpace(cubaseSnapshotScaleName) ? ResolveScaleNameFromCcValue(scaleCcValue) : cubaseSnapshotScaleName!;
                return true;
            }
        }

        private static string NormalizeScaleNameForCcMap(string scaleName)
        {
            if (string.Equals(scaleName, "Harmonic", StringComparison.OrdinalIgnoreCase))
            {
                return "Harmonic Minor";
            }
            if (string.Equals(scaleName, "Ling Ln", StringComparison.OrdinalIgnoreCase))
            {
                return "Chromatic";
            }
            return scaleName;
        }

        private static bool TryGetFixed15ScaleCcValue(string scaleName, out int ccValue)
        {
            ccValue = 0;
            string normalized = NormalizeScaleNameForCcMap(scaleName);
            for (int i = 0; i < AutoTune15ScaleCcMap.Length; i++)
            {
                if (string.Equals(AutoTune15ScaleCcMap[i].Name, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    ccValue = AutoTune15ScaleCcMap[i].CcValue;
                    return true;
                }
            }
            return false;
        }

        private static int FindClosestCcIndex(int[] map, int value)
        {
            if (map.Length == 0) return -1;

            int bestIndex = 0;
            int bestDistance = int.MaxValue;
            for (int i = 0; i < map.Length; i++)
            {
                int distance = Math.Abs(map[i] - value);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestIndex = i;
                }
            }

            return bestIndex;
        }

        private void Effect_Changed(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox cb || cb.Tag == null) return;
            bool isOn = cb.IsChecked == true;
            switch (cb.Tag.ToString())
            {
                case "Vang":
                    SendVangState(isOn, "Effect");
                    break;
                case "Tune":
                    SendMidiCC(CC_TUNE, isOn ? 0 : 127, 1, "Effect");
                    break;
                case "Mic":
                    SendMidiCC(CC_MIC, isOn ? 0 : 127, 1, "Effect");
                    break;
            }
        }

        private void SendVangState(bool isOn, string source)
        {
            int valVang = isOn ? 0 : 127;
            for (int ch = 1; ch <= 3; ch++)
            {
                SendMidiCC(CC_VANG, valVang, ch, source);
            }
        }

        private void SyncEffectStatesToCubase(string source)
        {
            if (!IsMidiOutputOpen()) return;
            SendVangState(VangOn, source);
            SendMidiCC(CC_TUNE, TuneOn ? 0 : 127, 1, source);
            SendMidiCC(CC_MIC, MicOn ? 0 : 127, 1, source);
        }

        private void btnRefreshMidi_Click(object sender, RoutedEventArgs e) => RefreshMidiDevices();

        private void btnSaveSettings_Click(object sender, RoutedEventArgs e)
        {
            if (cbMidiInput.SelectedItem == null || cbMidiOutput.SelectedItem == null) return;
            Properties.Settings.Default.LastMidiInput = cbMidiInput.SelectedItem.ToString();
            Properties.Settings.Default.LastMidiOutput = cbMidiOutput.SelectedItem.ToString();
            Properties.Settings.Default.Save();
            MessageBox.Show("Saved.");
        }

        private void LoadSavedSettings()
        {
            string savedIn = Properties.Settings.Default.LastMidiInput;
            string savedOut = Properties.Settings.Default.LastMidiOutput;
            if (!string.IsNullOrEmpty(savedIn)) cbMidiInput.SelectedItem = savedIn;
            if (!string.IsNullOrEmpty(savedOut)) cbMidiOutput.SelectedItem = savedOut;
        }

        private void BtnPitchDown_Click(object sender, RoutedEventArgs e) => UpdateBeatPitch(_currentPitchValue - 1.0);
        private void BtnPitchUp_Click(object sender, RoutedEventArgs e) => UpdateBeatPitch(_currentPitchValue + 1.0);

        private void BtnDownTune_Click(object sender, RoutedEventArgs e)
        {
            IsDownToneActive = true;
            IsUpToneActive = false;
            UpdateVocalPitch(-1);
            BeginTonePauseWindow("Ha tone");
        }

        private void BtnUpTune_Click(object sender, RoutedEventArgs e)
        {
            IsDownToneActive = false;
            IsUpToneActive = true;
            UpdateVocalPitch(1);
            BeginTonePauseWindow("Len tone");
        }

        private void UpdateSliderValue(TextBlock txt, Slider slider, double delta)
        {
            slider.Value = Math.Clamp(slider.Value + delta, slider.Minimum, slider.Maximum);
            txt.Text = slider.Value.ToString(slider.Value % 1 == 0 ? "0" : "0.00");
        }

        private void UpdateBeatPitch(double newValue)
        {
            _currentPitchValue = Math.Clamp(newValue, -12, 12);
            string formatted = _currentPitchValue.ToString("+0.0;-0.0;0.0");
            BeatValueDisplay = formatted;
            if (txtBeatValue != null) txtBeatValue.Text = formatted;

            if (!IsMidiOutputOpen()) return;
            int midiValue = (int)Math.Round((_currentPitchValue + 12) / 24.0 * 127);
            SendMidiCC(beatCC, midiValue, 1, "Beat");
        }

        private void UpdateVocalPitch(int direction)
        {
            currentVocalNoteIndex += direction;
            if (currentVocalNoteIndex > 11) currentVocalNoteIndex = 0;
            if (currentVocalNoteIndex < 0) currentVocalNoteIndex = 11;

            int midiValue = KeyToMidiValue(currentVocalNoteIndex);
            SendMidiCC(CubaseKeyCc, midiValue, CubaseKeyScaleChannel, "Tone +/-");
            UpdateStatusDisplay(NoteNames[currentVocalNoteIndex] + " CHROMATIC");
        }

        private void UpdateStatusDisplay(string text)
        {
            if (!string.Equals(StatusDisplayText, text, StringComparison.Ordinal))
            {
                StatusDisplayText = text;
            }

            if (TxtStatusDisplayMain != null &&
                !string.Equals(TxtStatusDisplayMain.Text, text, StringComparison.Ordinal))
            {
                TxtStatusDisplayMain.Text = text;
            }
        }

        private void UpdateStatusSourceBadge(string mode)
        {
            TextBlock? txtStatusSourceBadge = FindName("TxtStatusSourceBadge") as TextBlock;
            Border? statusSourceBadge = FindName("StatusSourceBadge") as Border;
            if (txtStatusSourceBadge == null || statusSourceBadge == null) return;

            string normalized = mode?.Trim() ?? "";
            if (string.Equals(normalized, "SAVED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "Saved Song", StringComparison.OrdinalIgnoreCase))
            {
                txtStatusSourceBadge.Text = "◆ SAVED";
                txtStatusSourceBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F5C04A")!);
                statusSourceBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2C2412")!);
                statusSourceBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#5A4720")!);
                return;
            }

            if (string.Equals(normalized, "SCAN", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "SCANNING", StringComparison.OrdinalIgnoreCase))
            {
                txtStatusSourceBadge.Text = "◍ AUTO";
                txtStatusSourceBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8FD9FF")!);
                statusSourceBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#162635")!);
                statusSourceBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2A516D")!);
                return;
            }

            txtStatusSourceBadge.Text = "◍ AUTO";
            txtStatusSourceBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#23E8C0")!);
            statusSourceBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1A2232")!);
            statusSourceBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2F3B54")!);
        }

        private void UpdateFooterStatus(string text)
        {
            if (TxtStatus != null && !string.Equals(TxtStatus.Text, text, StringComparison.Ordinal))
            {
                TxtStatus.Text = text;
            }
        }

        private void UpdateSendCycleStatus(string text)
        {
            if (FindName("TxtSendCycleStatus") is TextBlock sendCycleStatus)
            {
                if (!string.Equals(sendCycleStatus.Text, text, StringComparison.Ordinal))
                {
                    sendCycleStatus.Text = text;
                }
            }
        }

        private int GetAutoSendRemainingSeconds()
        {
            if (nextAutoSendAtUtc == DateTime.MinValue) return MidiSendIntervalSeconds;
            double remaining = (nextAutoSendAtUtc - DateTime.UtcNow).TotalSeconds;
            if (remaining <= 0) return 0;
            return (int)Math.Ceiling(remaining);
        }

        private void BeginTonePauseWindow(string source)
        {
            isKeyScaleSendPaused = true;
            keyScalePauseUntilUtc = DateTime.UtcNow.AddSeconds(TonePauseSeconds);
            if (tonePauseTimer != null && !tonePauseTimer.IsEnabled)
            {
                tonePauseTimer.Start();
            }
            UpdateSendCycleStatus($"{source}: tam dung gui {TonePauseSeconds}s");
            UpdateFooterStatus($"{source}: tam dung gui key/scale {TonePauseSeconds}s.");
        }

        private int GetKeyScalePauseRemainingSeconds()
        {
            if (!isKeyScaleSendPaused) return 0;
            double remaining = (keyScalePauseUntilUtc - DateTime.UtcNow).TotalSeconds;
            if (remaining <= 0) return 0;
            return (int)Math.Ceiling(remaining);
        }

        private void TonePauseTimer_Tick(object? sender, EventArgs e)
        {
            if (!isAutoDetectRunning && !isKeyScaleSendPaused)
            {
                tonePauseTimer?.Stop();
                UpdateSendCycleStatus("Da Send Tone");
                return;
            }

            if (isKeyScaleSendPaused)
            {
                int pauseRemain = GetKeyScalePauseRemainingSeconds();
                if (pauseRemain <= 0)
                {
                    EndTonePauseWindowAndResume(sendNow: true);
                    return;
                }

                string mode = IsDownToneActive ? "Ha tone" : (IsUpToneActive ? "Len tone" : "Tone");
                UpdateSendCycleStatus($"{mode}: tam dung gui {pauseRemain}s");
                return;
            }

            if (!hasDetectionResult)
            {
                UpdateSendCycleStatus($"Cho ket qua de gui ({MidiSendIntervalSeconds}s)");
                return;
            }

            int sendRemain = GetAutoSendRemainingSeconds();
            if (sendRemain <= 0)
            {
                UpdateSendCycleStatus("Dang gui key/scale...");
                return;
            }

            UpdateSendCycleStatus($"Gui key/scale sau {sendRemain}s");
        }

        private void EndTonePauseWindowAndResume(bool sendNow)
        {
            bool wasPaused = isKeyScaleSendPaused;
            isKeyScaleSendPaused = false;
            keyScalePauseUntilUtc = DateTime.MinValue;
            IsDownToneActive = false;
            IsUpToneActive = false;

            if (!wasPaused)
            {
                if (!isAutoDetectRunning) tonePauseTimer?.Stop();
                return;
            }

            if (sendNow && hasDetectionResult && IsMidiOutputOpen())
            {
                SendDetectedToCubase(lastDetectedKeyIndex, lastDetectedScaleIndex, force: true);
                nextAutoSendAtUtc = DateTime.UtcNow.AddSeconds(MidiSendIntervalSeconds);
            }

            if (isAutoDetectRunning)
            {
                if (tonePauseTimer != null && !tonePauseTimer.IsEnabled)
                {
                    tonePauseTimer.Start();
                }

                if (hasDetectionResult)
                {
                    UpdateSendCycleStatus($"Gui key/scale sau {MidiSendIntervalSeconds}s");
                }
                else
                {
                    UpdateSendCycleStatus($"Cho ket qua de gui ({MidiSendIntervalSeconds}s)");
                }
            }
            else
            {
                tonePauseTimer?.Stop();
                UpdateSendCycleStatus("Da Send Tone");
            }

            if (sendNow)
            {
                UpdateFooterStatus("Da khoi phuc gui key/scale realtime (chu ky 5s).");
            }
        }

        private void BtnAutoDo_Click(object sender, RoutedEventArgs e)
        {
            if (isAutoDoToggleBusy)
            {
                UpdateFooterStatus("Dang xu ly Auto Do...");
                return;
            }

            isAutoDoToggleBusy = true;
            if (isAutoDetectRunning)
            {
                StopAutoDetect("Auto detect off.");
                isAutoDoToggleBusy = false;
                return;
            }

            try
            {
                StartAutoDetect();
            }
            finally
            {
                isAutoDoToggleBusy = false;
            }
        }

        private void StartAutoDetect()
        {
            try
            {
                StopAutoDetectInternal();
                lock (loopbackBufferLock) loopbackMonoBuffer.Clear();
                detectionHistory.Clear();
                lastAnalyzerSource = "C++ Service";
                if (btnAutoDoToggle != null) btnAutoDoToggle.Content = "Dang...";
                UpdateFooterStatus("Auto detect dang khoi dong...");

                loopbackCapture = new WasapiLoopbackCapture();
                captureSampleRate = loopbackCapture.WaveFormat.SampleRate;
                captureChannels = loopbackCapture.WaveFormat.Channels;

                loopbackCapture.DataAvailable += LoopbackCapture_DataAvailable;
                loopbackCapture.RecordingStopped += LoopbackCapture_RecordingStopped;
                loopbackCapture.StartRecording();

                autoDetectTimer?.Start();
                midiSendTimer?.Start();
                isAutoDetectRunning = true;
                isAnalysisRunning = false;
                nextAutoSendAtUtc = DateTime.UtcNow.AddSeconds(MidiSendIntervalSeconds);
                if (tonePauseTimer != null && !tonePauseTimer.IsEnabled)
                {
                    tonePauseTimer.Start();
                }
                UpdateSendCycleStatus($"Cho ket qua de gui ({MidiSendIntervalSeconds}s)");

                if (btnAutoDoToggle != null) btnAutoDoToggle.Content = "Dung Do";
                UpdateFooterStatus("Auto detect listening... auto-send to Cubase every 5s.");
            }
            catch (Exception ex)
            {
                StopAutoDetectInternal();
                UpdateFooterStatus("Auto detect start failed: " + ex.Message);
            }
        }
        private void StopAutoDetect(string statusText)
        {
            StopAutoDetectInternal();
            UpdateFooterStatus(statusText);
        }

        private void StopAutoDetectInternal()
        {
            autoDetectTimer?.Stop();
            midiSendTimer?.Stop();
            isAutoDetectRunning = false;
            isAnalysisRunning = false;
            detectionHistory.Clear();
            lastAnalyzerSource = "C++ Service";
            EndTonePauseWindowAndResume(sendNow: false);
            nextAutoSendAtUtc = DateTime.MinValue;
            tonePauseTimer?.Stop();
            UpdateSendCycleStatus("Da Send Tone");

            if (loopbackCapture != null)
            {
                loopbackCapture.DataAvailable -= LoopbackCapture_DataAvailable;
                loopbackCapture.RecordingStopped -= LoopbackCapture_RecordingStopped;
                try { loopbackCapture.StopRecording(); } catch { }
                loopbackCapture.Dispose();
                loopbackCapture = null;
            }

            if (btnAutoDoToggle != null) btnAutoDoToggle.Content = "Auto Do";
        }

        private bool EnsureAnalyzerServiceReady(out string status)
        {
            status = "";

            if (analyzerServiceProcess != null && !analyzerServiceProcess.HasExited)
            {
                if (TryPingAnalyzerService()) return true;
                StopAnalyzerServiceProcess();
            }

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string exePath = Path.Combine(baseDir, AnalyzerServiceExeName);
            if (!File.Exists(exePath))
            {
                status = $"Missing {AnalyzerServiceExeName} in app folder.";
                return false;
            }

            try
            {
                analyzerServiceProcess = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = exePath,
                        WorkingDirectory = baseDir,
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = false,
                        CreateNoWindow = true
                    }
                };

                analyzerServiceProcess.Start();
                for (int i = 0; i < 20; i++)
                {
                    if (TryPingAnalyzerService())
                    {
                        return true;
                    }
                    Thread.Sleep(100);
                }

                status = "Analyzer service did not respond.";
                StopAnalyzerServiceProcess();
                return false;
            }
            catch (Exception ex)
            {
                status = "Analyzer service start failed: " + ex.Message;
                StopAnalyzerServiceProcess();
                return false;
            }
        }

        private bool TryPingAnalyzerService()
        {
            if (analyzerServiceProcess == null || analyzerServiceProcess.HasExited)
            {
                return false;
            }

            try
            {
                analyzerServiceProcess.StandardInput.WriteLine("PING");
                Task<string?> readTask = analyzerServiceProcess.StandardOutput.ReadLineAsync();
                if (!readTask.Wait(900)) return false;
                return string.Equals(readTask.Result, "PONG", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        private void StopAnalyzerServiceProcess()
        {
            if (analyzerServiceProcess == null) return;
            try
            {
                if (!analyzerServiceProcess.HasExited)
                {
                    analyzerServiceProcess.StandardInput.WriteLine("QUIT");
                    if (!analyzerServiceProcess.WaitForExit(600))
                    {
                        analyzerServiceProcess.Kill(true);
                    }
                }
            }
            catch
            {
                try
                {
                    if (!analyzerServiceProcess.HasExited) analyzerServiceProcess.Kill(true);
                }
                catch { }
            }
            finally
            {
                analyzerServiceProcess.Dispose();
                analyzerServiceProcess = null;
            }
        }

        private void LoopbackCapture_RecordingStopped(object? sender, StoppedEventArgs e)
        {
            if (e.Exception != null)
            {
                Dispatcher.Invoke(() => StopAutoDetect("Auto detect stopped: " + e.Exception.Message));
            }
        }

        private void LoopbackCapture_DataAvailable(object? sender, WaveInEventArgs e)
        {
            if (loopbackCapture == null) return;

            int channels = Math.Max(1, captureChannels);
            int bits = loopbackCapture.WaveFormat.BitsPerSample;
            int bytesPerSample = Math.Max(1, bits / 8);
            int blockAlign = Math.Max(1, bytesPerSample * channels);
            int frameCount = e.BytesRecorded / blockAlign;
            if (frameCount <= 0) return;

            lock (loopbackBufferLock)
            {
                for (int frame = 0; frame < frameCount; frame++)
                {
                    int frameOffset = frame * blockAlign;
                    float mono = 0f;

                    for (int ch = 0; ch < channels; ch++)
                    {
                        int sampleOffset = frameOffset + ch * bytesPerSample;
                        mono += ReadSample(e.Buffer, sampleOffset, bytesPerSample, bits);
                    }

                    mono /= channels;
                    loopbackMonoBuffer.Enqueue(mono);
                }

                int maxSamples = captureSampleRate * AutoDetectMaxBufferSeconds;
                while (loopbackMonoBuffer.Count > maxSamples) loopbackMonoBuffer.Dequeue();
            }
        }

        private static float ReadSample(byte[] buffer, int offset, int bytesPerSample, int bitsPerSample)
        {
            if (offset < 0 || offset + bytesPerSample > buffer.Length) return 0f;
            if (bitsPerSample == 32) return BitConverter.ToSingle(buffer, offset);

            if (bitsPerSample == 16)
            {
                short s = BitConverter.ToInt16(buffer, offset);
                return s / 32768f;
            }

            if (bitsPerSample == 24)
            {
                int sample = (buffer[offset + 2] << 16) | (buffer[offset + 1] << 8) | buffer[offset];
                if ((sample & 0x800000) != 0) sample |= unchecked((int)0xFF000000);
                return sample / 8388608f;
            }

            return 0f;
        }

        private void AutoDetectTimer_Tick(object? sender, EventArgs e)
        {
            if (!isAutoDetectRunning || isAnalysisRunning) return;

            if (TryApplySavedSongFromClipboard())
            {
                UpdateStatusSourceBadge("SAVED");
                return;
            }

            float[] snapshot;
            int sampleRate;
            lock (loopbackBufferLock)
            {
                sampleRate = captureSampleRate;
                int minSamples = sampleRate * AutoDetectMinBufferSeconds;
                if (loopbackMonoBuffer.Count < minSamples)
                {
                    UpdateStatusSourceBadge("SCAN");
                    UpdateFooterStatus("Auto detect collecting data...");
                    return;
                }

                snapshot = loopbackMonoBuffer.ToArray();
            }

            isAnalysisRunning = true;
            UpdateStatusSourceBadge("SCAN");
            try
            {
                DetectionResult result = AnalyzeAudioSnapshot(snapshot, sampleRate);
                if (!isAutoDetectRunning) return;

                if (!result.Success)
                {
                    UpdateFooterStatus("Auto detect: " + result.Message);
                    return;
                }

                DetectionResult stable = StabilizeDetection(result);
                if (!stable.Success)
                {
                    UpdateFooterStatus(stable.Message);
                    return;
                }

                ApplyDetectionResult(stable.Bpm, stable.KeyIndex, stable.ScaleIndex, stable.Confidence);
            }
            catch (Exception ex)
            {
                UpdateFooterStatus("Analyze error: " + ex.Message);
            }
            finally
            {
                isAnalysisRunning = false;
            }
        }

        private void MidiSendTimer_Tick(object? sender, EventArgs e)
        {
            if (!isAutoDetectRunning || !hasDetectionResult || !IsMidiOutputOpen()) return;

            if (isKeyScaleSendPaused)
            {
                int remain = GetKeyScalePauseRemainingSeconds();
                if (remain <= 0)
                {
                    EndTonePauseWindowAndResume(sendNow: true);
                }
                else
                {
                    UpdateFooterStatus($"Tam dung gui key/scale do Ha/Len tone: {remain}s.");
                }
                return;
            }

            nextAutoSendAtUtc = DateTime.UtcNow.AddSeconds(MidiSendIntervalSeconds);
            SendDetectedToCubase(lastDetectedKeyIndex, lastDetectedScaleIndex);
            UpdateSendCycleStatus($"Gui key/scale sau {MidiSendIntervalSeconds}s");
            GetCurrentSendValues(out int keyValue, out int scaleValue, out string keyName, out string scaleName);
            UpdateFooterStatus(
                $"Auto send 5s -> CH1 CC20:{keyName}({keyValue}) | CH1 CC9:{scaleName}({scaleValue})");
        }

        private DetectionResult AnalyzeAudioSnapshot(float[] samples, int sampleRate)
        {
            if (!TryAnalyzeWithCppService(samples, sampleRate, out int bpm, out int keyIndex, out int scaleIndex, out double confidence, out string error))
            {
                return DetectionResult.Fail(error);
            }

            bool refined = TryRefineCppDetectionWithManagedModel(samples, sampleRate, ref keyIndex, ref scaleIndex, ref confidence);
            lastAnalyzerSource = refined ? "C++ Service + Refine" : "C++ Service";
            return DetectionResult.Ok(bpm, keyIndex, scaleIndex, confidence);
        }

        private bool TryRefineCppDetectionWithManagedModel(
            float[] samples,
            int sampleRate,
            ref int keyIndex,
            ref int scaleIndex,
            ref double confidence)
        {
            int majorIndex = GetScaleIndexByName("Major");
            int minorIndex = GetScaleIndexByName("Minor");
            if (majorIndex < 0 || minorIndex < 0) return false;

            int analysisSeconds = Math.Clamp(AnalyzerRequestSeconds, 8, AutoDetectMaxBufferSeconds);
            int wantedSamples = sampleRate * analysisSeconds;
            int copyCount = Math.Min(wantedSamples, samples.Length);
            if (copyCount < sampleRate * 4) return false;

            float[] segment = new float[copyCount];
            Array.Copy(samples, samples.Length - copyCount, segment, 0, copyCount);

            if (!TryExtractChroma(segment, sampleRate, out double[] chroma, out double tonalClarity))
            {
                return false;
            }

            if (!EstimateScaleAndKey(chroma, tonalClarity, out int managedKey, out int managedScale, out double managedConf))
            {
                return false;
            }

            managedKey = Math.Clamp(managedKey, 0, 11);
            managedScale = Math.Clamp(managedScale, 0, ScaleDefinitions.Length - 1);
            managedConf = Math.Clamp(managedConf, 0, 1);
            confidence = Math.Clamp(confidence, 0, 1);

            bool cppTonal = IsTonalMajorMinor(scaleIndex, majorIndex, minorIndex);
            bool managedTonal = IsTonalMajorMinor(managedScale, majorIndex, minorIndex);
            if (!managedTonal)
            {
                return false;
            }

            if (!cppTonal)
            {
                if (managedConf >= Math.Max(0.24, confidence + 0.10))
                {
                    keyIndex = managedKey;
                    scaleIndex = managedScale;
                    confidence = Math.Clamp((managedConf * 0.86) + (confidence * 0.14), 0, 1);
                    return true;
                }

                return false;
            }

            if (keyIndex == managedKey && scaleIndex == managedScale)
            {
                confidence = Math.Clamp((confidence * 0.72) + (managedConf * 0.28), 0, 1);
                return false;
            }

            NormalizeChromaInPlace(chroma);

            bool cppMajor = scaleIndex == majorIndex;
            bool managedMajor = managedScale == majorIndex;
            double cppStrength = ComputeModeCandidateStrength(chroma, keyIndex, cppMajor);
            double managedStrength = ComputeModeCandidateStrength(chroma, managedKey, managedMajor);
            bool relativePair = AreRelativeMajorMinorPair(keyIndex, scaleIndex, managedKey, managedScale, majorIndex, minorIndex);

            bool shouldSwitch =
                relativePair
                    ? (managedStrength >= cppStrength + 0.008 || managedConf >= confidence + 0.05)
                    : (managedConf >= confidence + 0.16 && managedStrength >= cppStrength + 0.012);

            if (!shouldSwitch &&
                managedScale == scaleIndex &&
                managedConf >= confidence + 0.10 &&
                managedStrength >= cppStrength + 0.010)
            {
                shouldSwitch = true;
            }

            if (!shouldSwitch)
            {
                return false;
            }

            keyIndex = managedKey;
            scaleIndex = managedScale;
            confidence = Math.Clamp((managedConf * 0.84) + (confidence * 0.16), 0, 1);
            return true;
        }

        private bool TryAnalyzeWithCppService(
            float[] samples,
            int sampleRate,
            out int bpm,
            out int keyIndex,
            out int scaleIndex,
            out double confidence,
            out string error)
        {
            bpm = 0;
            keyIndex = 0;
            scaleIndex = GetScaleIndexByName("Chromatic");
            confidence = 0;
            error = "";

            if (!EnsureAnalyzerServiceReady(out string serviceStatus))
            {
                error = serviceStatus;
                return false;
            }

            int analysisSeconds = Math.Clamp(AnalyzerRequestSeconds, 8, AutoDetectMaxBufferSeconds);
            int wantedSamples = sampleRate * analysisSeconds;
            int copyCount = Math.Min(wantedSamples, samples.Length);
            if (copyCount < sampleRate * 4)
            {
                error = "not enough audio yet";
                return false;
            }

            float[] segment = new float[copyCount];
            Array.Copy(samples, samples.Length - copyCount, segment, 0, copyCount);

            string tempDir = Path.Combine(Path.GetTempPath(), "AutoTuneTool");
            Directory.CreateDirectory(tempDir);
            string tempFile = Path.Combine(tempDir, $"analyze_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.wav");

            try
            {
                WriteMonoWaveFile(tempFile, segment, sampleRate);
                string command = $"ANALYZE|{tempFile}";
                if (!TrySendAnalyzerCommand(command, out string response))
                {
                    // Auto-recover once to avoid stale hung service sessions.
                    StopAnalyzerServiceProcess();
                    if (!EnsureAnalyzerServiceReady(out string restartStatus))
                    {
                        error = "analyzer restart failed: " + restartStatus;
                        return false;
                    }

                    if (!TrySendAnalyzerCommand(command, out response))
                    {
                        error = $"analyzer service no response (>{AnalyzerQueryTimeoutMs / 1000}s)";
                        return false;
                    }
                }

                if (response.StartsWith("ERR|", StringComparison.Ordinal))
                {
                    error = response.Substring(4);
                    return false;
                }

                // OK|bpm|keyIndex|scaleIndex|confidence
                string[] parts = response.Split('|');
                if (parts.Length < 5 || !string.Equals(parts[0], "OK", StringComparison.Ordinal))
                {
                    error = "invalid analyzer response";
                    return false;
                }

                if (!int.TryParse(parts[1], out bpm))
                {
                    error = "invalid bpm";
                    return false;
                }
                if (!int.TryParse(parts[2], out keyIndex))
                {
                    error = "invalid key";
                    return false;
                }
                if (!int.TryParse(parts[3], out scaleIndex))
                {
                    error = "invalid scale";
                    return false;
                }

                if (!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out confidence))
                {
                    confidence = 0.3;
                }

                keyIndex = Math.Clamp(keyIndex, 0, 11);
                scaleIndex = Math.Clamp(scaleIndex, 0, ScaleDefinitions.Length - 1);
                confidence = Math.Clamp(confidence, 0, 1);
                return true;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempFile)) File.Delete(tempFile);
                }
                catch { }
            }
        }

        private bool TrySendAnalyzerCommand(string command, out string response)
        {
            response = "";
            if (analyzerServiceProcess == null || analyzerServiceProcess.HasExited) return false;

            try
            {
                analyzerServiceProcess.StandardInput.WriteLine(command);
                Task<string?> readTask = analyzerServiceProcess.StandardOutput.ReadLineAsync();
                if (!readTask.Wait(AnalyzerQueryTimeoutMs)) return false;
                response = readTask.Result ?? "";
                return !string.IsNullOrWhiteSpace(response);
            }
            catch
            {
                return false;
            }
        }

        private static void WriteMonoWaveFile(string filePath, float[] monoSamples, int sampleRate)
        {
            WaveFormat format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
            using WaveFileWriter writer = new(filePath, format);
            writer.WriteSamples(monoSamples, 0, monoSamples.Length);
        }

        private static int EstimateTempo(float[] samples, int sampleRate, out double confidence)
        {
            confidence = 0;
            if (!TryBuildOnsetEnvelope(samples, sampleRate, out double[] onset, out double frameRate))
            {
                return 0;
            }

            int minLag = (int)Math.Round(frameRate * 60.0 / 200.0);
            int maxLag = (int)Math.Round(frameRate * 60.0 / 65.0);
            maxLag = Math.Min(maxLag, onset.Length - 2);
            if (minLag >= maxLag || minLag <= 0)
            {
                return 0;
            }

            int lagCount = maxLag - minLag + 1;
            double[] lagScores = new double[lagCount];

            double bestScore = 0;
            int bestLag = minLag;

            for (int lag = minLag; lag <= maxLag; lag++)
            {
                double baseCorr = ComputeOnsetCorrelation(onset, lag);
                if (baseCorr <= 1e-9)
                {
                    lagScores[lag - minLag] = 0;
                    continue;
                }

                double halfCorr = lag / 2 >= minLag ? ComputeOnsetCorrelation(onset, lag / 2) : 0;
                double doubleCorr = lag * 2 <= maxLag ? ComputeOnsetCorrelation(onset, lag * 2) : 0;
                double tripleCorr = (lag * 3) / 2 <= maxLag ? ComputeOnsetCorrelation(onset, (lag * 3) / 2) : 0;

                double score = (baseCorr * 0.62) + (doubleCorr * 0.23) + (halfCorr * 0.10) + (tripleCorr * 0.05);
                lagScores[lag - minLag] = score;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestLag = lag;
                }
            }

            if (bestScore <= 1e-6)
            {
                return 0;
            }

            double secondScore = 0;
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                if (Math.Abs(lag - bestLag) <= 2) continue;
                double score = lagScores[lag - minLag];
                if (score > secondScore) secondScore = score;
            }

            double refinedLag = bestLag;
            if (bestLag > minLag && bestLag < maxLag)
            {
                double y1 = lagScores[(bestLag - 1) - minLag];
                double y2 = lagScores[bestLag - minLag];
                double y3 = lagScores[(bestLag + 1) - minLag];
                double denom = y1 - (2.0 * y2) + y3;
                if (Math.Abs(denom) > 1e-9)
                {
                    double offset = 0.5 * (y1 - y3) / denom;
                    refinedLag += Math.Clamp(offset, -0.5, 0.5);
                }
            }

            double bpm = 60.0 * frameRate / refinedLag;
            bpm = NormalizeTempoIntoRange(bpm, 70, 178);

            double halfBpm = bpm / 2.0;
            if (halfBpm >= 65 && halfBpm <= 200)
            {
                int halfLag = (int)Math.Round(frameRate * 60.0 / halfBpm);
                double halfScore = ComputeOnsetCorrelation(onset, halfLag);
                if (halfScore > bestScore * 0.97 && halfBpm >= 78)
                {
                    bpm = halfBpm;
                    bestScore = halfScore;
                }
            }

            double doubleBpm = bpm * 2.0;
            if (doubleBpm >= 65 && doubleBpm <= 200)
            {
                int doubleLag = (int)Math.Round(frameRate * 60.0 / doubleBpm);
                double doubleScore = ComputeOnsetCorrelation(onset, doubleLag);
                if (doubleScore > bestScore * 1.03 && doubleBpm <= 168)
                {
                    bpm = doubleBpm;
                    bestScore = doubleScore;
                }
            }

            double separation = Math.Max(0, bestScore - secondScore);
            confidence = Math.Clamp((bestScore * 0.55) + (separation * 1.35), 0, 1);
            return (int)Math.Round(Math.Clamp(bpm, 60, 200));
        }

        private static bool TryBuildOnsetEnvelope(float[] samples, int sampleRate, out double[] onset, out double frameRate)
        {
            onset = Array.Empty<double>();
            frameRate = 0;

            const int fftSize = 2048;
            const int hop = 512;
            const int fftLog2 = 11;
            if (samples.Length < fftSize * 3) return false;

            int frameCount = (samples.Length - fftSize) / hop;
            if (frameCount < 24) return false;

            onset = new double[frameCount];
            double[] window = BuildHannWindow(fftSize);
            Complex[] buffer = new Complex[fftSize];

            double prevLow = 0;
            double prevMid = 0;
            double prevHigh = 0;
            int usedFrames = 0;

            for (int frame = 0; frame < frameCount; frame++)
            {
                int start = frame * hop;

                double mean = 0;
                for (int i = 0; i < fftSize; i++)
                {
                    mean += samples[start + i];
                }
                mean /= fftSize;

                for (int i = 0; i < fftSize; i++)
                {
                    float value = (float)((samples[start + i] - mean) * window[i]);
                    buffer[i].X = value;
                    buffer[i].Y = 0;
                }

                FastFourierTransform.FFT(true, fftLog2, buffer);

                double low = 0;
                double mid = 0;
                double high = 0;
                for (int bin = 2; bin < fftSize / 2; bin++)
                {
                    double freq = (double)bin * sampleRate / fftSize;
                    if (freq < 35 || freq > 6000) continue;

                    double mag = Math.Sqrt((buffer[bin].X * buffer[bin].X) + (buffer[bin].Y * buffer[bin].Y));
                    if (mag <= 1e-9) continue;

                    double compressed = Math.Log10(1.0 + (mag * 90.0));
                    if (freq < 140) low += compressed;
                    else if (freq < 1200) mid += compressed;
                    else high += compressed;
                }

                double flux =
                    (Math.Max(0, low - prevLow) * 0.45) +
                    (Math.Max(0, mid - prevMid) * 0.95) +
                    (Math.Max(0, high - prevHigh) * 1.10);

                onset[frame] = flux;
                prevLow = low;
                prevMid = mid;
                prevHigh = high;

                if (flux > 1e-8) usedFrames++;
            }

            if (usedFrames < 8) return false;

            double[] smoothed = new double[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                double center = onset[i] * 0.50;
                double prev = i > 0 ? onset[i - 1] * 0.25 : 0;
                double next = i < frameCount - 1 ? onset[i + 1] * 0.25 : 0;
                smoothed[i] = center + prev + next;
            }

            const int radius = 8;
            for (int i = 0; i < frameCount; i++)
            {
                int from = Math.Max(0, i - radius);
                int to = Math.Min(frameCount - 1, i + radius);
                double localMean = 0;
                int count = 0;
                for (int j = from; j <= to; j++)
                {
                    localMean += smoothed[j];
                    count++;
                }

                localMean /= Math.Max(1, count);
                onset[i] = Math.Max(0, smoothed[i] - (localMean * 0.88));
            }

            double maxValue = 0;
            for (int i = 0; i < onset.Length; i++)
            {
                if (onset[i] > maxValue) maxValue = onset[i];
            }
            if (maxValue <= 1e-9) return false;

            for (int i = 0; i < onset.Length; i++)
            {
                onset[i] /= maxValue;
            }

            frameRate = (double)sampleRate / hop;
            return true;
        }

        private static double ComputeOnsetCorrelation(double[] onset, int lag)
        {
            if (lag <= 0 || lag >= onset.Length) return 0;

            double dot = 0;
            double normA = 0;
            double normB = 0;
            for (int i = lag; i < onset.Length; i++)
            {
                double a = onset[i];
                double b = onset[i - lag];
                dot += a * b;
                normA += a * a;
                normB += b * b;
            }

            if (normA <= 1e-12 || normB <= 1e-12) return 0;
            return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
        }

        private static double NormalizeTempoIntoRange(double bpm, double minBpm, double maxBpm)
        {
            if (bpm <= 0) return 0;
            while (bpm < minBpm) bpm *= 2.0;
            while (bpm > maxBpm) bpm /= 2.0;
            return bpm;
        }

        private static bool TryExtractChroma(float[] samples, int sampleRate, out double[] chroma, out double tonalClarity)
        {
            chroma = new double[12];
            tonalClarity = 0;

            const int fftSize = 4096;
            const int hop = 1024;
            const int fftLog2 = 12;
            const double minFreq = 50.0;
            const double maxFreq = 5000.0;
            if (samples.Length < fftSize * 2) return false;

            double[] window = BuildHannWindow(fftSize);
            double tuningOffset = EstimateTuningOffsetSemitone(samples, sampleRate, fftSize, hop, fftLog2, window, minFreq, maxFreq);

            int frameCount = (samples.Length - fftSize) / hop;
            if (frameCount < 6) return false;

            Complex[] buffer = new Complex[fftSize];
            double[] magBuffer = new double[fftSize / 2];
            double[] frameChroma = new double[12];
            int usedFrames = 0;

            for (int frame = 0; frame < frameCount; frame++)
            {
                int start = frame * hop;
                double mean = 0;
                for (int i = 0; i < fftSize; i++)
                {
                    mean += samples[start + i];
                }
                mean /= fftSize;

                float prev = 0;
                for (int i = 0; i < fftSize; i++)
                {
                    float centered = (float)(samples[start + i] - mean);
                    float preEmphasis = centered - (0.96f * prev);
                    prev = centered;
                    buffer[i].X = preEmphasis * (float)window[i];
                    buffer[i].Y = 0;
                }

                FastFourierTransform.FFT(true, fftLog2, buffer);

                double frameMaxMag = 0;
                for (int bin = 2; bin < magBuffer.Length; bin++)
                {
                    double mag = Math.Sqrt((buffer[bin].X * buffer[bin].X) + (buffer[bin].Y * buffer[bin].Y));
                    magBuffer[bin] = mag;
                    if (mag > frameMaxMag) frameMaxMag = mag;
                }

                if (frameMaxMag <= 1e-9) continue;
                double peakGate = frameMaxMag * 0.12;

                Array.Clear(frameChroma, 0, frameChroma.Length);
                int peakCount = 0;

                for (int bin = 3; bin < magBuffer.Length - 1; bin++)
                {
                    double mag = magBuffer[bin];
                    if (mag < peakGate) continue;
                    if (mag <= magBuffer[bin - 1] || mag < magBuffer[bin + 1]) continue;

                    double freq = (double)bin * sampleRate / fftSize;
                    if (freq < minFreq || freq > maxFreq) continue;

                    double neighborhood = (magBuffer[bin - 1] + magBuffer[bin + 1]) * 0.5;
                    double prominence = Math.Max(0, mag - neighborhood);
                    if (prominence <= peakGate * 0.12) continue;

                    double weight = Math.Log10(1.0 + (prominence * 180.0));
                    if (weight <= 1e-6) continue;

                    AddHpcpContribution(frameChroma, freq, tuningOffset, weight);
                    if ((freq * 2.0) <= maxFreq) AddHpcpContribution(frameChroma, freq * 2.0, tuningOffset, weight * 0.60);
                    if ((freq * 3.0) <= maxFreq) AddHpcpContribution(frameChroma, freq * 3.0, tuningOffset, weight * 0.34);
                    if ((freq * 4.0) <= maxFreq) AddHpcpContribution(frameChroma, freq * 4.0, tuningOffset, weight * 0.20);

                    peakCount++;
                }

                if (peakCount < 2) continue;

                double frameTotal = 0;
                for (int i = 0; i < 12; i++) frameTotal += frameChroma[i];
                if (frameTotal <= 1e-9) continue;

                for (int i = 0; i < 12; i++)
                {
                    double normalized = frameChroma[i] / frameTotal;
                    chroma[i] += Math.Sqrt(normalized);
                }

                usedFrames++;
            }

            if (usedFrames < 4) return false;

            double total = 0;
            for (int i = 0; i < 12; i++) total += chroma[i];
            if (total <= 1e-9) return false;
            for (int i = 0; i < 12; i++) chroma[i] /= total;

            double minValue = double.MaxValue;
            for (int i = 0; i < 12; i++)
            {
                if (chroma[i] < minValue) minValue = chroma[i];
            }

            for (int i = 0; i < 12; i++)
            {
                chroma[i] = Math.Max(0, chroma[i] - (minValue * 0.70));
            }

            total = 0;
            for (int i = 0; i < 12; i++) total += chroma[i];
            if (total <= 1e-9) return false;
            for (int i = 0; i < 12; i++) chroma[i] /= total;

            double entropy = 0;
            for (int i = 0; i < 12; i++)
            {
                double p = chroma[i];
                if (p > 1e-12) entropy -= p * Math.Log(p);
            }
            tonalClarity = Math.Clamp(1.0 - (entropy / Math.Log(12.0)), 0, 1);
            return true;
        }

        private static double EstimateTuningOffsetSemitone(
            float[] samples,
            int sampleRate,
            int fftSize,
            int hop,
            int fftLog2,
            double[] window,
            double minFreq,
            double maxFreq)
        {
            const int histogramBins = 121;
            double[] histogram = new double[histogramBins];
            int frameCount = (samples.Length - fftSize) / hop;
            if (frameCount < 4) return 0;

            Complex[] buffer = new Complex[fftSize];
            double[] magBuffer = new double[fftSize / 2];
            int usedPeaks = 0;

            for (int frame = 0; frame < frameCount; frame += 2)
            {
                int start = frame * hop;

                double mean = 0;
                for (int i = 0; i < fftSize; i++)
                {
                    mean += samples[start + i];
                }
                mean /= fftSize;

                for (int i = 0; i < fftSize; i++)
                {
                    buffer[i].X = (float)((samples[start + i] - mean) * window[i]);
                    buffer[i].Y = 0;
                }

                FastFourierTransform.FFT(true, fftLog2, buffer);

                double frameMaxMag = 0;
                for (int bin = 2; bin < magBuffer.Length; bin++)
                {
                    double mag = Math.Sqrt((buffer[bin].X * buffer[bin].X) + (buffer[bin].Y * buffer[bin].Y));
                    magBuffer[bin] = mag;
                    if (mag > frameMaxMag) frameMaxMag = mag;
                }

                if (frameMaxMag <= 1e-9) continue;
                double peakGate = frameMaxMag * 0.20;

                for (int bin = 3; bin < magBuffer.Length - 1; bin++)
                {
                    double mag = magBuffer[bin];
                    if (mag < peakGate) continue;
                    if (mag <= magBuffer[bin - 1] || mag < magBuffer[bin + 1]) continue;

                    double freq = (double)bin * sampleRate / fftSize;
                    if (freq < minFreq || freq > maxFreq) continue;

                    double midi = 69.0 + 12.0 * Math.Log(freq / 440.0, 2.0);
                    double offset = midi - Math.Round(midi);
                    int idx = (int)Math.Round((offset + 0.5) * (histogramBins - 1));
                    idx = Math.Clamp(idx, 0, histogramBins - 1);
                    histogram[idx] += Math.Sqrt(mag);
                    usedPeaks++;
                }
            }

            if (usedPeaks < 24) return 0;

            double[] smooth = new double[histogramBins];
            for (int i = 0; i < histogramBins; i++)
            {
                double prev = i > 0 ? histogram[i - 1] * 0.25 : 0;
                double curr = histogram[i] * 0.50;
                double next = i < histogramBins - 1 ? histogram[i + 1] * 0.25 : 0;
                smooth[i] = prev + curr + next;
            }

            int bestIndex = 0;
            double bestValue = smooth[0];
            for (int i = 1; i < smooth.Length; i++)
            {
                if (smooth[i] > bestValue)
                {
                    bestValue = smooth[i];
                    bestIndex = i;
                }
            }

            return (bestIndex / (double)(histogramBins - 1)) - 0.5;
        }

        private static void AddHpcpContribution(double[] chroma, double freq, double tuningOffset, double weight)
        {
            if (freq <= 0 || weight <= 0) return;

            double midi = 69.0 + 12.0 * Math.Log(freq / 440.0, 2.0) - tuningOffset;
            double pitchClass = ((midi % 12.0) + 12.0) % 12.0;
            int center = (int)Math.Floor(pitchClass);

            const double sigma = 0.34;
            for (int step = -2; step <= 2; step++)
            {
                int idx = (center + step + 120) % 12;
                double target = center + step;
                double distance = Math.Abs(pitchClass - target);
                if (distance > 6.0) distance = 12.0 - distance;

                double kernel = Math.Exp(-(distance * distance) / (2.0 * sigma * sigma));
                if (kernel > 1e-4)
                {
                    chroma[idx] += weight * kernel;
                }
            }
        }

        private static bool EstimateScaleAndKey(double[] chroma, double tonalClarity, out int keyIndex, out int scaleIndex, out double confidence)
        {
            keyIndex = 0;
            scaleIndex = 0;
            confidence = 0;

            if (chroma.Length != 12) return false;

            int majorIndex = GetScaleIndexByName("Major");
            int minorIndex = GetScaleIndexByName("Minor");
            int chromaticIndex = GetScaleIndexByName("Chromatic");
            if (majorIndex < 0 || minorIndex < 0) return false;
            if (chromaticIndex < 0) chromaticIndex = 0;

            double total = 0;
            for (int i = 0; i < 12; i++)
            {
                total += Math.Max(0, chroma[i]);
            }
            if (total <= 1e-9) return false;

            double[] normalizedChroma = new double[12];
            for (int i = 0; i < 12; i++)
            {
                normalizedChroma[i] = Math.Max(0, chroma[i]) / total;
            }

            double[] majorScores = new double[12];
            double[] minorScores = new double[12];

            double bestScore = double.MinValue;
            double secondScore = double.MinValue;
            int bestKey = 0;
            int bestScale = majorIndex;

            for (int root = 0; root < 12; root++)
            {
                double majorScore = ScoreModeCandidate(normalizedChroma, root, true);
                majorScores[root] = majorScore;
                if (majorScore > bestScore)
                {
                    secondScore = bestScore;
                    bestScore = majorScore;
                    bestKey = root;
                    bestScale = majorIndex;
                }
                else if (majorScore > secondScore)
                {
                    secondScore = majorScore;
                }

                double minorScore = ScoreModeCandidate(normalizedChroma, root, false);
                minorScores[root] = minorScore;
                if (minorScore > bestScore)
                {
                    secondScore = bestScore;
                    bestScore = minorScore;
                    bestKey = root;
                    bestScale = minorIndex;
                }
                else if (minorScore > secondScore)
                {
                    secondScore = minorScore;
                }
            }
            if (bestScore <= double.MinValue / 2) return false;

            bool selectedMajor = bestScale == majorIndex;
            double selectedModeScore = selectedMajor ? majorScores[bestKey] : minorScores[bestKey];
            double oppositeModeScore = selectedMajor ? minorScores[bestKey] : majorScores[bestKey];
            double modeGap = Math.Max(0, selectedModeScore - oppositeModeScore);
            double separation = Math.Max(0, bestScore - secondScore);

            confidence = Math.Clamp((separation * 2.25) + (tonalClarity * 0.50) + (modeGap * 0.60), 0, 1);

            keyIndex = bestKey;
            scaleIndex = bestScale;

            const double MinTonalClarity = 0.09;
            const double MinSeparation = 0.035;
            const double MinModeGap = 0.020;
            if (tonalClarity < MinTonalClarity || separation < MinSeparation || modeGap < MinModeGap || confidence < 0.16)
            {
                int dominantPc = 0;
                double maxEnergy = normalizedChroma[0];
                for (int i = 1; i < 12; i++)
                {
                    if (normalizedChroma[i] > maxEnergy)
                    {
                        maxEnergy = normalizedChroma[i];
                        dominantPc = i;
                    }
                }

                keyIndex = dominantPc;
                scaleIndex = chromaticIndex;
                confidence = Math.Min(confidence, 0.52);
            }

            return true;
        }

        private static string NormalizeScaleNameForDefinition(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Chromatic";

            if (string.Equals(name, "Ling 1", StringComparison.OrdinalIgnoreCase))
            {
                return "Ling Ln";
            }
            if (string.Equals(name, "Harmonic Minor", StringComparison.OrdinalIgnoreCase))
            {
                return "Harmonic";
            }
            if (string.Equals(name, "Jazz Melodic Minor", StringComparison.OrdinalIgnoreCase))
            {
                return "Minor";
            }
            if (string.Equals(name, "Dorian", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Phrygian", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Locrian", StringComparison.OrdinalIgnoreCase))
            {
                return "Minor";
            }
            if (string.Equals(name, "Lydian", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Mixolydian", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Major Pentatonic", StringComparison.OrdinalIgnoreCase))
            {
                return "Major";
            }
            if (string.Equals(name, "Minor Pentatonic", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Blues", StringComparison.OrdinalIgnoreCase))
            {
                return "Minor";
            }
            if (string.Equals(name, "Whole Tone", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Diminished", StringComparison.OrdinalIgnoreCase))
            {
                return "Chromatic";
            }

            return name;
        }

        private int GetNoteIndexByName(string noteName)
        {
            if (string.IsNullOrWhiteSpace(noteName)) return -1;
            for (int i = 0; i < NoteNames.Length; i++)
            {
                if (string.Equals(NoteNames[i], noteName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private static int GetScaleIndexByName(string name)
        {
            name = NormalizeScaleNameForDefinition(name);

            for (int i = 0; i < ScaleDefinitions.Length; i++)
            {
                if (string.Equals(ScaleDefinitions[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        private static double ScoreModeCandidate(double[] chroma, int root, bool isMajor)
        {
            double[] profileA = isMajor ? MajorKeyProfile : MinorKeyProfile;
            double[] profileB = isMajor ? MajorTemperleyProfile : MinorTemperleyProfile;
            bool[] scaleMask = isMajor ? MajorScaleMask : MinorScaleMask;

            double profileScoreA = ScoreKeyProfile(chroma, root, profileA);
            double profileScoreB = ScoreKeyProfile(chroma, root, profileB);
            double membership = ScoreScaleMembership(chroma, root, scaleMask);
            double triadScore = ScoreTriad(chroma, root, isMajor);

            double tonicEnergy = chroma[root];
            double seventhEnergy = chroma[(root + (isMajor ? 11 : 10)) % 12];

            return
                (profileScoreA * 0.45) +
                (profileScoreB * 0.30) +
                (membership * 0.18) +
                (triadScore * 0.20) +
                (tonicEnergy * 0.07) +
                (seventhEnergy * 0.03);
        }

        private static double ScoreKeyProfile(double[] chroma, int root, double[] profile)
        {
            double dot = 0;
            double chromaNorm = 0;
            double profileNorm = 0;

            for (int pc = 0; pc < 12; pc++)
            {
                double observed = Math.Max(0, chroma[pc]);
                double expected = profile[(pc - root + 12) % 12];
                dot += observed * expected;
                chromaNorm += observed * observed;
                profileNorm += expected * expected;
            }

            double denom = Math.Sqrt(chromaNorm) * Math.Sqrt(profileNorm);
            if (denom <= 1e-9) return 0;
            return dot / denom;
        }

        private static double ScoreScaleMembership(double[] chroma, int root, bool[] scaleMask)
        {
            double inScale = 0;
            double outScale = 0;
            int inCount = 0;
            int outCount = 0;

            for (int pc = 0; pc < 12; pc++)
            {
                int interval = (pc - root + 12) % 12;
                if (scaleMask[interval])
                {
                    inScale += chroma[pc];
                    inCount++;
                }
                else
                {
                    outScale += chroma[pc];
                    outCount++;
                }
            }

            double inAvg = inScale / Math.Max(1, inCount);
            double outAvg = outScale / Math.Max(1, outCount);
            return (inAvg * 1.35) - (outAvg * 0.90);
        }

        private static double ScoreTriad(double[] chroma, int root, bool isMajor)
        {
            int thirdInterval = isMajor ? 4 : 3;
            int avoidInterval = isMajor ? 3 : 4;

            double rootEnergy = Math.Sqrt(Math.Max(0, chroma[root]));
            double thirdEnergy = Math.Sqrt(Math.Max(0, chroma[(root + thirdInterval) % 12]));
            double fifthEnergy = Math.Sqrt(Math.Max(0, chroma[(root + 7) % 12]));
            double avoidEnergy = Math.Sqrt(Math.Max(0, chroma[(root + avoidInterval) % 12]));

            return
                (rootEnergy * 0.58) +
                (thirdEnergy * 0.30) +
                (fifthEnergy * 0.22) -
                (avoidEnergy * 0.14);
        }

        private static bool IsTonalMajorMinor(int scaleIndex, int majorIndex, int minorIndex)
        {
            return scaleIndex == majorIndex || scaleIndex == minorIndex;
        }

        private static bool AreRelativeMajorMinorPair(
            int keyA,
            int scaleA,
            int keyB,
            int scaleB,
            int majorIndex,
            int minorIndex)
        {
            if (scaleA == majorIndex && scaleB == minorIndex)
            {
                return keyB == ((keyA + 9) % 12);
            }

            if (scaleA == minorIndex && scaleB == majorIndex)
            {
                return keyA == ((keyB + 9) % 12);
            }

            return false;
        }

        private static void NormalizeChromaInPlace(double[] chroma)
        {
            double sum = 0;
            for (int i = 0; i < chroma.Length; i++)
            {
                chroma[i] = Math.Max(0, chroma[i]);
                sum += chroma[i];
            }

            if (sum <= 1e-12) return;
            for (int i = 0; i < chroma.Length; i++)
            {
                chroma[i] /= sum;
            }
        }

        private static double ComputeModePolarity(double[] chroma, int root)
        {
            double majorThird = chroma[(root + 4) % 12];
            double minorThird = chroma[(root + 3) % 12];
            double majorSeventh = chroma[(root + 11) % 12];
            double minorSeventh = chroma[(root + 10) % 12];
            return ((majorThird - minorThird) * 0.72) + ((majorSeventh - minorSeventh) * 0.28);
        }

        private static double ComputeModeCandidateStrength(double[] chroma, int root, bool isMajor)
        {
            double baseScore = ScoreModeCandidate(chroma, root, isMajor);
            double polarity = ComputeModePolarity(chroma, root);
            double signedPolarity = isMajor ? polarity : -polarity;
            double tonic = chroma[root];
            double fifth = chroma[(root + 7) % 12];
            return baseScore + (signedPolarity * 0.25) + (tonic * 0.09) + (fifth * 0.04);
        }

        private static bool[] BuildScaleMask(params int[] intervals)
        {
            bool[] mask = new bool[12];
            for (int i = 0; i < intervals.Length; i++)
            {
                int idx = (intervals[i] % 12 + 12) % 12;
                mask[idx] = true;
            }

            return mask;
        }

        private static double[] NormalizeProfile(double[] profile)
        {
            if (profile.Length == 0) return profile;

            double norm = 0;
            for (int i = 0; i < profile.Length; i++)
            {
                norm += profile[i] * profile[i];
            }

            norm = Math.Sqrt(norm);
            if (norm <= 1e-12) return profile;

            double[] normalized = new double[profile.Length];
            for (int i = 0; i < profile.Length; i++)
            {
                normalized[i] = profile[i] / norm;
            }

            return normalized;
        }

        private static double[] BuildHannWindow(int size)
        {
            double[] window = new double[size];
            for (int i = 0; i < size; i++) window[i] = 0.5 * (1.0 - Math.Cos((2.0 * Math.PI * i) / (size - 1)));
            return window;
        }

        private DetectionResult StabilizeDetection(DetectionResult raw)
        {
            detectionHistory.Enqueue(raw);
            while (detectionHistory.Count > DetectionHistorySize)
            {
                detectionHistory.Dequeue();
            }

            int historyCount = detectionHistory.Count;
            if (historyCount == 0)
            {
                return raw;
            }

            int chromaticIndex = GetScaleIndexByName("Chromatic");

            var groups = new Dictionary<(int Key, int Scale), (double Weight, double BpmWeighted, double ConfidenceWeighted, int Hits)>();
            int seq = 0;
            foreach (DetectionResult item in detectionHistory)
            {
                seq++;
                double recency = 0.58 + (0.42 * (seq / (double)historyCount));
                double weight = Math.Max(0.05, item.Confidence) * recency;

                if (chromaticIndex >= 0 && item.ScaleIndex == chromaticIndex)
                {
                    bool currentlyChromatic = hasDetectionResult && lastDetectedScaleIndex == chromaticIndex;
                    weight *= currentlyChromatic ? 0.82 : 0.70;
                    if (item.Confidence < 0.24) weight *= 0.75;
                }

                var key = (item.KeyIndex, item.ScaleIndex);
                if (!groups.TryGetValue(key, out var current))
                {
                    current = (0, 0, 0, 0);
                }

                current.Weight += weight;
                current.BpmWeighted += item.Bpm * weight;
                current.ConfidenceWeighted += item.Confidence * weight;
                current.Hits += 1;
                groups[key] = current;
            }

            (int Key, int Scale) bestGroup = (raw.KeyIndex, raw.ScaleIndex);
            double bestWeight = double.MinValue;
            double secondWeight = double.MinValue;

            foreach (var kv in groups)
            {
                if (kv.Value.Weight > bestWeight)
                {
                    secondWeight = bestWeight;
                    bestWeight = kv.Value.Weight;
                    bestGroup = kv.Key;
                }
                else if (kv.Value.Weight > secondWeight)
                {
                    secondWeight = kv.Value.Weight;
                }
            }

            if (chromaticIndex >= 0 && bestGroup.Scale == chromaticIndex)
            {
                (int Key, int Scale) bestTonal = bestGroup;
                double bestTonalWeight = double.MinValue;

                foreach (var kv in groups)
                {
                    if (kv.Key.Scale == chromaticIndex) continue;
                    if (kv.Value.Weight > bestTonalWeight)
                    {
                        bestTonalWeight = kv.Value.Weight;
                        bestTonal = kv.Key;
                    }
                }

                if (bestTonalWeight > 0 && bestTonalWeight >= (bestWeight * 0.82))
                {
                    secondWeight = bestWeight;
                    bestWeight = bestTonalWeight;
                    bestGroup = bestTonal;
                }
            }

            var chosen = groups[bestGroup];
            int bpm = (int)Math.Round(chosen.BpmWeighted / Math.Max(1e-9, chosen.Weight));
            double confidenceAvg = chosen.ConfidenceWeighted / Math.Max(1e-9, chosen.Weight);
            double dominance = bestWeight <= 1e-9
                ? 0
                : Math.Clamp((bestWeight - Math.Max(0, secondWeight)) / bestWeight, 0, 1);
            double confidence = Math.Clamp((confidenceAvg * 0.72) + (dominance * 0.28), 0, 1);

            if (hasDetectionResult)
            {
                bool changed =
                    bestGroup.Key != lastDetectedKeyIndex ||
                    bestGroup.Scale != lastDetectedScaleIndex;

                if (changed)
                {
                    bool movingOutOfChromatic =
                        chromaticIndex >= 0 &&
                        lastDetectedScaleIndex == chromaticIndex &&
                        bestGroup.Scale != chromaticIndex;
                    bool movingToChromatic =
                        chromaticIndex >= 0 &&
                        bestGroup.Scale == chromaticIndex &&
                        lastDetectedScaleIndex != chromaticIndex;

                    int minHits = movingOutOfChromatic ? 1 : (movingToChromatic ? 3 : 2);
                    double minDominance = movingOutOfChromatic ? 0.08 : (movingToChromatic ? 0.20 : 0.16);
                    double minConfidence = movingOutOfChromatic
                        ? MinReliableConfidence
                        : (movingToChromatic ? (MinReliableConfidence + 0.10) : (MinReliableConfidence + 0.05));

                    bool insufficientVotes = chosen.Hits < minHits;
                    bool weakDominance = dominance < minDominance;
                    bool weakConfidence = confidence < minConfidence;
                    double secondsSinceApply = lastDetectionAppliedUtc == DateTime.MinValue
                        ? double.MaxValue
                        : (DateTime.UtcNow - lastDetectionAppliedUtc).TotalSeconds;
                    bool onlyScaleFlip = bestGroup.Key == lastDetectedKeyIndex && bestGroup.Scale != lastDetectedScaleIndex;
                    int keyDistance = Math.Abs(bestGroup.Key - lastDetectedKeyIndex);
                    keyDistance = Math.Min(keyDistance, 12 - keyDistance);
                    bool smallMove = keyDistance <= 2;
                    bool rapidFlipGuard =
                        secondsSinceApply < 3.0 &&
                        smallMove &&
                        confidence < (onlyScaleFlip ? 0.56 : 0.46) &&
                        !movingOutOfChromatic;
                    if (insufficientVotes || weakDominance || weakConfidence)
                    {
                        return DetectionResult.Fail(
                            $"hold previous {NoteNames[lastDetectedKeyIndex]} {ScaleDefinitions[lastDetectedScaleIndex].Name}, waiting stable...");
                    }
                    if (rapidFlipGuard)
                    {
                        return DetectionResult.Fail(
                            $"hold previous {NoteNames[lastDetectedKeyIndex]} {ScaleDefinitions[lastDetectedScaleIndex].Name}, smoothing switch...");
                    }
                }
            }

            if (confidence < MinReliableConfidence)
            {
                if (hasDetectionResult)
                {
                    return DetectionResult.Fail($"low confidence {confidence:0.00}, keeping previous result");
                }

                return DetectionResult.Fail($"analyzing... confidence {confidence:0.00}");
            }

            return DetectionResult.Ok(bpm, bestGroup.Key, bestGroup.Scale, confidence);
        }

        private void ApplyDetectionResult(int bpm, int keyIndex, int scaleIndex, double confidence)
        {
            string scaleName = ScaleDefinitions[scaleIndex].Name;
            hasDetectionResult = true;
            lastDetectedTempo = bpm;
            lastDetectedKeyIndex = keyIndex;
            lastDetectedScaleIndex = scaleIndex;
            lastDetectionAppliedUtc = DateTime.UtcNow;
            currentVocalNoteIndex = keyIndex;

            if (!string.Equals(lastAnalyzerSource, "Saved Song", StringComparison.OrdinalIgnoreCase))
            {
                useSavedCcOverride = false;
                savedOverrideKeyCcValue = 0;
                savedOverrideScaleCcValue = 0;
                savedOverrideKeyName = "";
                savedOverrideScaleName = "";
            }

            UpdateStatusDisplay($"{NoteNames[keyIndex]} {scaleName.ToUpperInvariant()} | {bpm} BPM");
            UpdateStatusSourceBadge(lastAnalyzerSource);
            UpdateFooterStatus($"Analyzed[{lastAnalyzerSource}]: {NoteNames[keyIndex]} {scaleName} | {bpm} BPM | conf {confidence:0.00}");
        }

        private void SendDetectedToCubase(int keyIndex, int scaleIndex, bool force = false)
        {
            if (isKeyScaleSendPaused && !force)
            {
                return;
            }

            if (!IsMidiOutputOpen())
            {
                UpdateFooterStatus("Select MIDI output first.");
                return;
            }

            int keyCcValue;
            int scaleCcValue;
            string sourceTag;
            if (useSavedCcOverride)
            {
                keyCcValue = Math.Clamp(savedOverrideKeyCcValue, 0, 127);
                scaleCcValue = Math.Clamp(savedOverrideScaleCcValue, 0, 127);
                sourceTag = "Saved";
            }
            else
            {
                keyCcValue = KeyToMidiValue(keyIndex);
                scaleCcValue = ScaleToMidiValue(scaleIndex);
                sourceTag = "Detected";
            }

            // Mapping theo Cubase MIDI Remote bạn đã gửi:
            // CH1 CC20 = Key, CH1 CC9 = Scale
            SendMidiCC(CubaseKeyCc, keyCcValue, CubaseKeyScaleChannel, sourceTag);
            SendScaleCcWithRetry(scaleCcValue, sourceTag);
        }

        private void GetCurrentSendValues(out int keyCcValue, out int scaleCcValue, out string keyName, out string scaleName)
        {
            if (useSavedCcOverride)
            {
                keyCcValue = Math.Clamp(savedOverrideKeyCcValue, 0, 127);
                scaleCcValue = Math.Clamp(savedOverrideScaleCcValue, 0, 127);
                keyName = string.IsNullOrWhiteSpace(savedOverrideKeyName)
                    ? ResolveKeyNameFromCcValue(keyCcValue)
                    : savedOverrideKeyName;
                scaleName = string.IsNullOrWhiteSpace(savedOverrideScaleName)
                    ? ResolveScaleNameFromCcValue(scaleCcValue)
                    : savedOverrideScaleName;
                return;
            }

            keyCcValue = KeyToMidiValue(lastDetectedKeyIndex);
            scaleCcValue = ScaleToMidiValue(lastDetectedScaleIndex);
            keyName = NoteNames[Math.Clamp(lastDetectedKeyIndex, 0, NoteNames.Length - 1)];
            scaleName = ScaleDefinitions[Math.Clamp(lastDetectedScaleIndex, 0, ScaleDefinitions.Length - 1)].Name;
        }

        private void SendScaleCcWithRetry(int scaleCcValue, string source)
        {
            SendMidiCC(CubaseScaleCc, scaleCcValue, CubaseKeyScaleChannel, source);
        }

        private static int KeyToMidiValue(int keyIndex)
        {
            if (AutoTuneKeyCcValues.Length == 0) return 0;
            int idx = Math.Clamp(keyIndex, 0, AutoTuneKeyCcValues.Length - 1);
            return AutoTuneKeyCcValues[idx];
        }

        private static int ScaleToMidiValue(int scaleIndex)
        {
            int idx = Math.Clamp(scaleIndex, 0, ScaleDefinitions.Length - 1);

            // Hard-map critical modes to avoid any lookup mismatch.
            if (idx == 0) return 9;   // Major
            if (idx == 1) return 18;  // Minor
            if (idx == 2) return 0;   // Chromatic

            string normalized = NormalizeScaleNameForCcMap(ScaleDefinitions[idx].Name);
            if (string.Equals(normalized, "Harmonic Minor", StringComparison.OrdinalIgnoreCase))
            {
                return 27;
            }

            if (UseFixedAutoTune15ScaleMap && TryGetFixed15ScaleCcValue(ScaleDefinitions[idx].Name, out int fixedValue))
            {
                return fixedValue;
            }

            // Safe fallback for unknown scale names in current Auto-Tune mapping.
            return 0;
        }

        private static int[] BuildDiscreteCcMidpointMap(int itemCount)
        {
            if (itemCount <= 0) return Array.Empty<int>();

            int[] map = new int[itemCount];
            double bucket = 128.0 / itemCount;
            for (int i = 0; i < itemCount; i++)
            {
                int value = (int)Math.Round(((i + 0.5) * bucket) - 0.5);
                map[i] = Math.Clamp(value, 0, 127);
            }

            return map;
        }
        private void RunOneShotDetect(string source)
        {
            if (isAnalysisRunning)
            {
                UpdateFooterStatus("Analyzer is busy...");
                return;
            }

            float[] snapshot;
            int sampleRate;
            lock (loopbackBufferLock)
            {
                sampleRate = captureSampleRate;
                int minSamples = sampleRate * AutoDetectMinBufferSeconds;
                if (loopbackMonoBuffer.Count < minSamples)
                {
                    UpdateFooterStatus($"{source}: not enough audio yet.");
                    return;
                }
                snapshot = loopbackMonoBuffer.ToArray();
            }

            isAnalysisRunning = true;
            try
            {
                DetectionResult result = AnalyzeAudioSnapshot(snapshot, sampleRate);
                if (!result.Success)
                {
                    UpdateFooterStatus($"{source}: {result.Message}");
                    return;
                }

                DetectionResult stable = StabilizeDetection(result);
                if (!stable.Success)
                {
                    UpdateFooterStatus($"{source}: {stable.Message}");
                    return;
                }

                ApplyDetectionResult(stable.Bpm, stable.KeyIndex, stable.ScaleIndex, stable.Confidence);
                UpdateFooterStatus($"{source}: {NoteNames[stable.KeyIndex]} {ScaleDefinitions[stable.ScaleIndex].Name} | {stable.Bpm} BPM");
            }
            finally
            {
                isAnalysisRunning = false;
            }
        }

        private void BtnMicPlus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtMicValue, SliderMic, 1);
        private void BtnMicMinus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtMicValue, SliderMic, -1);
        private void SliderMic_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtMicValue != null) TxtMicValue.Text = SliderMic.Value.ToString("0"); }
        private void BtnVDaiPlus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtVDaiValue, SliderVDai, 0.1);
        private void BtnVDaiMinus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtVDaiValue, SliderVDai, -0.1);
        private void SliderVDai_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtVDaiValue != null) TxtVDaiValue.Text = SliderVDai.Value.ToString("0.00"); }
        private void BtnVNganPlus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtVNganValue, SliderVNgan, 0.1);
        private void BtnVNganMinus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtVNganValue, SliderVNgan, -0.1);
        private void SliderVNgan_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtVNganValue != null) TxtVNganValue.Text = SliderVNgan.Value.ToString("0.00"); }
        private void BtnDelayPlus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtDelayValue, SliderDelay, 0.1);
        private void BtnDelayMinus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtDelayValue, SliderDelay, -0.1);
        private void SliderDelay_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtDelayValue != null) TxtDelayValue.Text = SliderDelay.Value.ToString("0.00"); }
        private void BtnTunePlus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtTuneValue, SliderTune, 1);
        private void BtnTuneMinus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtTuneValue, SliderTune, -1);
        private void SliderTune_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtTuneValue != null) TxtTuneValue.Text = SliderTune.Value.ToString("0"); }
        private void BtnFlexPlus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtFlexValue, SliderFlex, 1);
        private void BtnFlexMinus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtFlexValue, SliderFlex, -1);
        private void SliderFlex_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtFlexValue != null) TxtFlexValue.Text = SliderFlex.Value.ToString("0"); }
        private void BtnNhacPlus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtNhacValue, SliderNhac, 1);
        private void BtnNhacMinus_Click(object sender, RoutedEventArgs e) => UpdateSliderValue(TxtNhacValue, SliderNhac, -1);
        private void SliderNhac_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (TxtNhacValue != null) TxtNhacValue.Text = SliderNhac.Value.ToString("0"); }

        private void BtnAutoKey_Click(object sender, RoutedEventArgs e)
        {
            if (!isAutoDetectRunning)
            {
                StartAutoDetect();
                if (isAutoDetectRunning)
                {
                    UpdateFooterStatus("Tone Do: auto detect started.");
                }
                return;
            }
            RunOneShotDetect("Tone Do");
        }

        private void BtnSendTune_Click(object sender, RoutedEventArgs e)
        {
            if (!hasDetectionResult)
            {
                UpdateFooterStatus("No detect result to send.");
                return;
            }

            if (isKeyScaleSendPaused)
            {
                int remain = GetKeyScalePauseRemainingSeconds();
                if (remain <= 0)
                {
                    EndTonePauseWindowAndResume(sendNow: true);
                }
                else
                {
                    UpdateFooterStatus($"Dang tam dung gui key/scale {remain}s do Ha/Len tone.");
                    UpdateSendCycleStatus($"Tam dung gui key/scale {remain}s");
                    return;
                }
            }

            SendDetectedToCubase(lastDetectedKeyIndex, lastDetectedScaleIndex);
            if (isAutoDetectRunning)
            {
                nextAutoSendAtUtc = DateTime.UtcNow.AddSeconds(MidiSendIntervalSeconds);
                UpdateSendCycleStatus($"Gui key/scale sau {MidiSendIntervalSeconds}s");
            }
            GetCurrentSendValues(out int keyValue, out int scaleValue, out string keyName, out string scaleName);
            UpdateFooterStatus(
                $"Send Tune: CH1 CC20 {keyName}({keyValue}) | CH1 CC9 {scaleName}({scaleValue}) | {lastDetectedTempo} BPM");
        }

        private void BtnSaveSong_Click(object sender, RoutedEventArgs e)
        {
            if (isSaveSongBusy)
            {
                UpdateFooterStatus("Dang luu bai, vui long cho...");
                return;
            }

            isSaveSongBusy = true;
            try
            {
                UpdateFooterStatus("Dang luu bai...");
                bool okYoutube = TryGetYoutubeContextForSave(
                    out string videoId,
                    out string youtubeUrl,
                    out string songTitle,
                    out string youtubeSource);
                bool hasYoutube = okYoutube;

                if (!hasYoutube)
                {
                    UpdateFooterStatus("Khong tim thay link YouTube tu trinh duyet dang mo (hoac clipboard).");
                    return;
                }

                if (string.IsNullOrWhiteSpace(songTitle))
                {
                    songTitle = videoId;
                }
                songTitle = SanitizeSongTitle(songTitle);

                bool hasCubaseSnapshot = TryGetCubaseKeyScaleSnapshot(
                    out int cubaseKeyCcValue,
                    out int cubaseScaleCcValue,
                    out string cubaseKeyName,
                    out string cubaseScaleName);
                int keyCcValue;
                int scaleCcValue;
                string keyName;
                string scaleName;
                string keyScaleSource;
                if (hasCubaseSnapshot)
                {
                    keyCcValue = cubaseKeyCcValue;
                    scaleCcValue = cubaseScaleCcValue;
                    keyName = cubaseKeyName;
                    scaleName = cubaseScaleName;
                    keyScaleSource = "Cubase";
                }
                else if (hasDetectionResult)
                {
                    GetCurrentSendValues(out keyCcValue, out scaleCcValue, out keyName, out scaleName);
                    keyScaleSource = useSavedCcOverride ? "SavedCache" : "AutoDetect";
                }
                else
                {
                    UpdateFooterStatus("Chua co key/scale de luu. Hay bat Auto Dò hoac de Cubase gui CC20/CC9 roi thu lai.");
                    return;
                }

                int keyIndex = GetNoteIndexByName(keyName);
                if (keyIndex < 0) keyIndex = FindClosestCcIndex(AutoTuneKeyCcValues, keyCcValue);
                keyIndex = Math.Clamp(keyIndex, 0, 11);

                int scaleIndex = GetScaleIndexByName(scaleName);
                if (scaleIndex < 0)
                {
                    scaleIndex = GetScaleIndexByName(ResolveScaleNameFromCcValue(scaleCcValue));
                }
                if (scaleIndex < 0)
                {
                    scaleIndex = GetScaleIndexByName("Chromatic");
                    if (scaleIndex < 0) scaleIndex = 2;
                }

                bool existed = savedSongsByVideoId.TryGetValue(videoId, out SavedSongEntry? existingEntry);
                SavedSongEntry entry = existingEntry ?? new SavedSongEntry();
                entry.VideoId = videoId;
                if (!string.IsNullOrWhiteSpace(songTitle))
                {
                    entry.SongTitle = songTitle;
                }
                entry.KeyIndex = keyIndex;
                entry.ScaleIndex = scaleIndex;
                entry.KeyCcValue = Math.Clamp(keyCcValue, 0, 127);
                entry.ScaleCcValue = Math.Clamp(scaleCcValue, 0, 127);
                entry.KeyName = keyName;
                entry.ScaleName = scaleName;
                entry.Bpm = Math.Clamp(lastDetectedTempo, 0, 300);
                entry.SavedAtUtc = DateTime.UtcNow;
                entry.HasExplicitKeyCc = true;
                entry.HasExplicitScaleCc = true;
                entry.YoutubeLinks ??= new List<string>();
                AddSavedSongLink(entry, youtubeUrl);
                entry.YoutubeUrl = entry.YoutubeLinks.FirstOrDefault() ?? youtubeUrl;

                savedSongsByVideoId[videoId] = entry;
                RebuildSavedSongUrlIndex();
                if (!SaveSongLibraryToDisk(out string saveError))
                {
                    UpdateFooterStatus("Luu bai that bai: " + saveError);
                    return;
                }

                lastResolvedYoutubeVideoId = videoId;
                lastResolvedYoutubeUrl = entry.YoutubeUrl;
                lastAppliedSavedVideoId = videoId;

                useSavedCcOverride = true;
                savedOverrideKeyCcValue = entry.KeyCcValue;
                savedOverrideScaleCcValue = entry.ScaleCcValue;
                savedOverrideKeyName = entry.KeyName;
                savedOverrideScaleName = entry.ScaleName;

                string createdMode = existed ? "update" : "new";
                UpdateFooterStatus(
                    $"Da luu ({createdMode}): {songTitle} | {videoId} | {entry.KeyName} {entry.ScaleName} | {entry.Bpm} BPM | CH1 CC20={entry.KeyCcValue}, CC9={entry.ScaleCcValue}" +
                    $" | links:{entry.YoutubeLinks.Count} | source {youtubeSource}+{keyScaleSource}");
            }
            catch (Exception ex)
            {
                UpdateFooterStatus("Luu bai that bai: " + ex.Message);
            }
            finally
            {
                isSaveSongBusy = false;
            }
        }

        private void BtnSongList_Click(object sender, RoutedEventArgs e)
        {
            if (savedSongsByVideoId.Count == 0)
            {
                MessageBox.Show("Chua co bai nao duoc luu.", "DS Bài", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            List<SavedSongEntry> list = savedSongsByVideoId.Values
                .OrderByDescending(x => x.SavedAtUtc)
                .ToList();

            List<string> lines = new();
            for (int i = 0; i < list.Count; i++)
            {
                SavedSongEntry x = list[i];
                string title = string.IsNullOrWhiteSpace(x.SongTitle) ? x.VideoId : x.SongTitle;
                string firstLink = "";
                if (x.YoutubeLinks != null && x.YoutubeLinks.Count > 0)
                {
                    firstLink = x.YoutubeLinks[0];
                }
                else if (!string.IsNullOrWhiteSpace(x.YoutubeUrl))
                {
                    firstLink = x.YoutubeUrl;
                }
                int linkCount = x.YoutubeLinks?.Count ?? (string.IsNullOrWhiteSpace(x.YoutubeUrl) ? 0 : 1);
                lines.Add(
                    $"{i + 1}. {title}{Environment.NewLine}" +
                    $"   {x.VideoId} | {x.KeyName} {x.ScaleName} | {x.Bpm} BPM | {x.SavedAtUtc.ToLocalTime():dd/MM HH:mm}{Environment.NewLine}" +
                    $"   links:{linkCount} | {firstLink}");
            }

            MessageBox.Show(string.Join(Environment.NewLine, lines), $"DS Bài ({list.Count})", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private sealed class SongLibraryStore
        {
            public List<SavedSongEntry> Songs { get; set; } = new();
        }

        private sealed class SavedSongEntry
        {
            public string VideoId { get; set; } = "";
            public string YoutubeUrl { get; set; } = "";
            public List<string> YoutubeLinks { get; set; } = new();
            public string SongTitle { get; set; } = "";
            public int KeyIndex { get; set; }
            public int ScaleIndex { get; set; }
            public int KeyCcValue { get; set; }
            public int ScaleCcValue { get; set; }
            public string KeyName { get; set; } = "";
            public string ScaleName { get; set; } = "";
            public int Bpm { get; set; }
            public DateTime SavedAtUtc { get; set; }
            public bool HasExplicitKeyCc { get; set; }
            public bool HasExplicitScaleCc { get; set; }
        }

        private sealed class ScaleDefinition
        {
            public ScaleDefinition(string name, bool detectable, params int[] intervals)
            {
                Name = name;
                Detectable = detectable;
                Mask = new bool[12];
                DegreeWeights = new double[12];

                for (int i = 0; i < intervals.Length; i++)
                {
                    int idx = (intervals[i] % 12 + 12) % 12;
                    if (!Mask[idx])
                    {
                        Mask[idx] = true;
                        NoteCount++;

                        double weight = 0.90;
                        if (idx == 0) weight = 1.45;
                        else if (idx == 7) weight = 1.15;
                        else if (idx == 3 || idx == 4) weight = 1.20;
                        else if (idx == 10 || idx == 11) weight = 0.78;

                        DegreeWeights[idx] = weight;
                        TotalWeight += weight;
                    }
                }

                IsChromatic = NoteCount >= 12;
                if (IsChromatic)
                {
                    TotalWeight = 0;
                    for (int i = 0; i < 12; i++)
                    {
                        DegreeWeights[i] = 0.45;
                        TotalWeight += DegreeWeights[i];
                    }
                }
            }

            public string Name { get; }
            public bool Detectable { get; }
            public bool[] Mask { get; }
            public double[] DegreeWeights { get; }
            public int NoteCount { get; private set; }
            public double TotalWeight { get; private set; }
            public bool IsChromatic { get; }
        }

        private sealed class DetectionResult
        {
            public bool Success { get; private set; }
            public int Bpm { get; private set; }
            public int KeyIndex { get; private set; }
            public int ScaleIndex { get; private set; }
            public double Confidence { get; private set; }
            public string Message { get; private set; } = "";

            public static DetectionResult Ok(int bpm, int keyIndex, int scaleIndex, double confidence) => new()
            {
                Success = true,
                Bpm = bpm,
                KeyIndex = keyIndex,
                ScaleIndex = scaleIndex,
                Confidence = confidence,
                Message = "ok"
            };

            public static DetectionResult Fail(string message) => new()
            {
                Success = false,
                Message = message
            };
        }
    }
}
