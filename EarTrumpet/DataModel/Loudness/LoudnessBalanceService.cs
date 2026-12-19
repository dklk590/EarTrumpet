using EarTrumpet.DataModel.Audio;
using EarTrumpet.DataModel.Storage;
using EarTrumpet.DataModel.WindowsAudio.Internal;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;

namespace EarTrumpet.DataModel.Loudness
{
    /// <summary>
    /// Per-playback-device loudness balance.
    ///
    /// For each enabled device: WASAPI loopback measures the real BS.1770 loudness
    /// of the mix, a slow AGC controller computes a gain toward the target
    /// (default -14 LUFS, Spotify's normalization standard), and the gain is
    /// applied by riding the device's session volumes around the baselines the
    /// user set. Session volume is the actuator because the loopback mix always
    /// includes it, which keeps the feedback loop well-defined; the endpoint
    /// (master) volume is never touched.
    ///
    /// Session policy: every non-system session on the device is ridden, including
    /// communications apps (there is no reliable way to tell them apart, and a
    /// call is programme material like any other). System sounds are excluded so
    /// short UI sounds are not pumped, and EarTrumpet's own loopback session is
    /// excluded by process id.
    /// </summary>
    public class LoudnessBalanceService
    {
        public static LoudnessBalanceService Current { get; private set; }

        /// <summary>Raised on the UI thread when a device's gain/status changes. Argument is the device id.</summary>
        public event EventHandler<string> DeviceStateChanged;

        private readonly ISettingsBag _settingsBag;
        private readonly Dispatcher _dispatcher;
        private readonly Dictionary<string, DeviceEngine> _engines = new Dictionary<string, DeviceEngine>();
        private IAudioDeviceManager _deviceManager;

        public LoudnessBalanceService(ISettingsBag settingsBag, Dispatcher dispatcher)
        {
            _settingsBag = settingsBag;
            _dispatcher = dispatcher;
            Current = this;
        }

        public void Attach(IAudioDeviceManager deviceManager)
        {
            _deviceManager = deviceManager;
            _deviceManager.Devices.CollectionChanged += OnDevicesChanged;
            foreach (var device in _deviceManager.Devices.ToArray())
            {
                EnsureEngine(device);
            }
        }

        public void Shutdown()
        {
            if (_deviceManager != null)
            {
                _deviceManager.Devices.CollectionChanged -= OnDevicesChanged;
                _deviceManager = null;
            }
            foreach (var engine in _engines.Values.ToArray())
            {
                engine.Stop(restoreBaselines: true);
            }
            _engines.Clear();
            if (Current == this)
            {
                Current = null;
            }
        }

        public LoudnessSettings GetSettings(IAudioDevice device)
        {
            return EnsureEngine(device).Settings.Clone();
        }

        public void UpdateSettings(IAudioDevice device, LoudnessSettings settings)
        {
            settings.DeviceId = device.Id;
            settings.Normalize();
            try
            {
                _settingsBag.Set(SettingsKey(device.Id), settings.Clone());
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"LoudnessBalanceService save settings failed: {ex}");
            }
            EnsureEngine(device).ApplySettings(settings.Clone());
        }

        public bool IsRunning(IAudioDevice device)
        {
            DeviceEngine engine;
            return _engines.TryGetValue(device.Id, out engine) && engine.IsRunning;
        }

        public double CurrentGainDb(IAudioDevice device)
        {
            DeviceEngine engine;
            return _engines.TryGetValue(device.Id, out engine) ? engine.GainDb : 0.0;
        }

        public string StatusText(IAudioDevice device)
        {
            DeviceEngine engine;
            return _engines.TryGetValue(device.Id, out engine) ? engine.StatusText : null;
        }

        private void OnDevicesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null)
            {
                foreach (IAudioDevice device in e.OldItems)
                {
                    DeviceEngine engine;
                    if (_engines.TryGetValue(device.Id, out engine))
                    {
                        // Device disappeared: stop measuring and put session
                        // volumes back where the user had them.
                        engine.Stop(restoreBaselines: true);
                        _engines.Remove(device.Id);
                    }
                }
            }
            if (e.NewItems != null)
            {
                foreach (IAudioDevice device in e.NewItems)
                {
                    EnsureEngine(device);
                }
            }
            if (e.Action == NotifyCollectionChangedAction.Reset && _deviceManager != null)
            {
                foreach (var device in _deviceManager.Devices.ToArray())
                {
                    EnsureEngine(device);
                }
            }
        }

        private DeviceEngine EnsureEngine(IAudioDevice device)
        {
            DeviceEngine engine;
            if (!_engines.TryGetValue(device.Id, out engine))
            {
                engine = new DeviceEngine(device, LoadSettings(device.Id), _dispatcher,
                    () => DeviceStateChanged?.Invoke(this, device.Id));
                _engines[device.Id] = engine;
                if (engine.Settings.Enabled)
                {
                    engine.Start();
                }
            }
            return engine;
        }

        private LoudnessSettings LoadSettings(string deviceId)
        {
            try
            {
                var settings = _settingsBag.Get(SettingsKey(deviceId), new LoudnessSettings());
                if (settings == null)
                {
                    settings = new LoudnessSettings();
                }
                settings.DeviceId = deviceId;
                settings.Normalize();
                return settings;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"LoudnessBalanceService load settings failed: {ex}");
                return new LoudnessSettings { DeviceId = deviceId };
            }
        }

        private static string SettingsKey(string deviceId)
        {
            // Endpoint ids are long and contain braces/backslashes; hash them so
            // the settings key stays short and registry/storage friendly.
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(deviceId ?? string.Empty));
                var builder = new StringBuilder("LoudnessBalance_");
                for (int i = 0; i < 16; i++)
                {
                    builder.Append(hash[i].ToString("x2"));
                }
                return builder.ToString();
            }
        }

        private class TrackedSession
        {
            public IAudioDeviceSessionInternal Session;
            public float Baseline;
            public float LastApplied;
            public bool HasApplied;
        }

        private class DeviceEngine
        {
            private static readonly int OwnProcessId = Process.GetCurrentProcess().Id;

            private readonly IAudioDevice _device;
            private readonly IAudioDeviceInternal _deviceInternal;
            private readonly Dispatcher _dispatcher;
            private readonly Action _notifyStateChanged;
            private readonly LoudnessController _controller = new LoudnessController();
            private readonly Dictionary<string, TrackedSession> _tracked =
                new Dictionary<string, TrackedSession>();
            private readonly object _snapshotLock = new object();

            private DispatcherTimer _timer;
            private LoopbackCapture _capture;
            private LoudnessSnapshot _latestSnapshot;
            private bool _hasSnapshot;
            private bool _snapshotConsumed = true;
            private double _appliedDb;
            private float _lastMasterRawVolume;
            private DateTime _lastTickUtc;
            private bool _stopping;
            private double _lastNotifiedGainDb = double.NaN;
            private string _error;

            public LoudnessSettings Settings { get; private set; }
            public bool IsRunning { get; private set; }
            public double GainDb => IsRunning ? _controller.GainDb : 0.0;

            public string StatusText
            {
                get
                {
                    if (_error != null)
                    {
                        return _error;
                    }
                    if (!IsRunning)
                    {
                        return null;
                    }
                    if (_controller.IsSilent)
                    {
                        return "silent";
                    }
                    double source = _controller.SourceProgrammeLufs;
                    return double.IsNaN(source) ? null : source.ToString("0.0") + " LUFS";
                }
            }

            public DeviceEngine(IAudioDevice device, LoudnessSettings settings,
                                Dispatcher dispatcher, Action notifyStateChanged)
            {
                _device = device;
                _deviceInternal = device as IAudioDeviceInternal;
                Settings = settings;
                _dispatcher = dispatcher;
                _notifyStateChanged = notifyStateChanged;
            }

            public void ApplySettings(LoudnessSettings settings)
            {
                Settings = settings;
                _controller.TargetLufs = settings.TargetLufs;
                _controller.Strength = settings.Strength;

                if (settings.Enabled)
                {
                    // Also covers toggling back on while the disable ramp is
                    // still running: cancel the stop instead of ending up
                    // enabled in settings but not running.
                    _stopping = false;
                    if (!IsRunning)
                    {
                        Start();
                    }
                }
                else if (IsRunning)
                {
                    // Ramp the applied gain back to 0 dB before restoring
                    // baselines, so disabling does not jump by the reserve.
                    _stopping = true;
                }
                Notify();
            }

            public void Start()
            {
                if (IsRunning || _deviceInternal == null || _deviceInternal.RawDevice == null)
                {
                    return;
                }
                _error = null;
                _stopping = false;
                _controller.Reset();
                _controller.TargetLufs = Settings.TargetLufs;
                _controller.Strength = Settings.Strength;
                _appliedDb = 0.0;
                _hasSnapshot = false;
                _snapshotConsumed = true;
                _lastMasterRawVolume = _deviceInternal.RawVolume;
                _lastTickUtc = DateTime.UtcNow;

                _tracked.Clear();
                foreach (var session in LeafSessions())
                {
                    _tracked[session.Id] = new TrackedSession
                    {
                        Session = session,
                        Baseline = session.RawVolume,
                        LastApplied = session.RawVolume,
                        HasApplied = false,
                    };
                }

                _capture = new LoopbackCapture(_deviceInternal.RawDevice, OnSnapshot, OnCaptureError);
                _capture.Start();

                _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(100),
                };
                _timer.Tick += OnTick;
                _timer.Start();
                IsRunning = true;
                Notify();
            }

            public void Stop(bool restoreBaselines)
            {
                if (_timer != null)
                {
                    _timer.Stop();
                    _timer.Tick -= OnTick;
                    _timer = null;
                }
                if (_capture != null)
                {
                    _capture.Dispose();
                    _capture = null;
                }
                if (restoreBaselines)
                {
                    RestoreBaselines();
                }
                _tracked.Clear();
                IsRunning = false;
                _stopping = false;
                _appliedDb = 0.0;
                Notify();
            }

            private void OnSnapshot(LoudnessSnapshot snapshot)
            {
                lock (_snapshotLock)
                {
                    _latestSnapshot = snapshot;
                    _hasSnapshot = true;
                    _snapshotConsumed = false;
                }
            }

            private void OnCaptureError(Exception ex)
            {
                _dispatcher.BeginInvoke((Action)(() =>
                {
                    _error = ex.Message;
                    Stop(restoreBaselines: true);
                }));
            }

            private void OnTick(object sender, EventArgs e)
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"LoudnessBalanceService tick failed: {ex}");
                    _error = ex.Message;
                    Stop(restoreBaselines: true);
                }
            }

            private void Tick()
            {
                DateTime now = DateTime.UtcNow;
                double dt = (now - _lastTickUtc).TotalSeconds;
                _lastTickUtc = now;
                if (dt <= 0.0 || dt > 1.0)
                {
                    dt = 0.1;
                }

                LoudnessSnapshot snapshot;
                bool haveSnapshot = false;
                lock (_snapshotLock)
                {
                    snapshot = _latestSnapshot;
                    haveSnapshot = _hasSnapshot && !_snapshotConsumed;
                    _snapshotConsumed = true;
                }

                if (haveSnapshot && !_stopping)
                {
                    // Feedback compensation: the snapshot was measured with
                    // _appliedDb (gain minus reserve) actually applied to the
                    // sessions, so the controller subtracts exactly that to
                    // estimate the source loudness at the user's baselines.
                    _controller.Update(snapshot, _appliedDb, dt);
                    if (_controller.ReacquireRequested && _capture != null && _capture.Meter != null)
                    {
                        _capture.Meter.ResetProgramme();
                    }
                }

                double targetAppliedDb = _stopping ? 0.0 : _controller.GainDb - Settings.ReserveDb;
                _appliedDb = MoveToward(_appliedDb, targetAppliedDb, 24.0 * dt);

                PollForUserChanges();
                ApplySessions();

                if (_stopping && Math.Abs(_appliedDb) < 0.05)
                {
                    Stop(restoreBaselines: true);
                    return;
                }
                NotifyIfGainChanged();
            }

            private void PollForUserChanges()
            {
                // Master volume: never fight the user. Freeze the controller and
                // re-acquire the programme estimate at the new level. (Whether
                // loopback includes master volume varies by device, so no offset
                // is assumed either way.)
                float masterRaw = _deviceInternal.RawVolume;
                if (Math.Abs(masterRaw - _lastMasterRawVolume) > 0.005f)
                {
                    _lastMasterRawVolume = masterRaw;
                    _controller.Freeze(2.0);
                    if (_capture != null && _capture.Meter != null)
                    {
                        _capture.Meter.ResetProgramme();
                    }
                }

                var current = LeafSessions();
                var currentIds = new HashSet<string>(current.Select(s => s.Id));
                foreach (string id in _tracked.Keys.Where(id => !currentIds.Contains(id)).ToArray())
                {
                    _tracked.Remove(id);
                }

                double factor = Math.Pow(10.0, _appliedDb / 20.0);
                foreach (var session in current)
                {
                    TrackedSession tracked;
                    if (!_tracked.TryGetValue(session.Id, out tracked))
                    {
                        // New session: its current volume is the user's baseline.
                        _tracked[session.Id] = new TrackedSession
                        {
                            Session = session,
                            Baseline = session.RawVolume,
                            LastApplied = session.RawVolume,
                            HasApplied = false,
                        };
                        continue;
                    }
                    tracked.Session = session;
                    if (tracked.HasApplied && Math.Abs(session.RawVolume - tracked.LastApplied) > 0.01f)
                    {
                        // The user (or the app itself) changed this session volume:
                        // adopt it as the new baseline instead of fighting it.
                        tracked.Baseline = Clamp01((float)(session.RawVolume / factor));
                        tracked.LastApplied = session.RawVolume;
                        _controller.Freeze(2.0);
                    }
                }
            }

            private void ApplySessions()
            {
                double factor = Math.Pow(10.0, _appliedDb / 20.0);
                foreach (var tracked in _tracked.Values)
                {
                    float desired = Clamp01((float)(tracked.Baseline * factor));
                    if (!tracked.HasApplied || Math.Abs(desired - tracked.LastApplied) > 0.0005f)
                    {
                        tracked.Session.SetRawVolume(desired);
                        tracked.LastApplied = desired;
                        tracked.HasApplied = true;
                    }
                }
            }

            private void RestoreBaselines()
            {
                foreach (var tracked in _tracked.Values)
                {
                    try
                    {
                        tracked.Session.SetRawVolume(Clamp01(tracked.Baseline));
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"LoudnessBalanceService restore failed: {ex}");
                    }
                }
            }

            private List<IAudioDeviceSessionInternal> LeafSessions()
            {
                var result = new List<IAudioDeviceSessionInternal>();
                var stack = new Stack<IAudioDeviceSession>(_device.Groups);
                while (stack.Count > 0)
                {
                    var session = stack.Pop();
                    if (session.Children != null && session.Children.Count > 0)
                    {
                        foreach (var child in session.Children)
                        {
                            stack.Push(child);
                        }
                        continue;
                    }
                    var internalSession = session as IAudioDeviceSessionInternal;
                    if (internalSession == null ||
                        session.IsSystemSoundsSession ||
                        session.ProcessId == OwnProcessId ||
                        session.State == SessionState.Expired ||
                        session.State == SessionState.Moved)
                    {
                        continue;
                    }
                    result.Add(internalSession);
                }
                return result;
            }

            private void NotifyIfGainChanged()
            {
                if (double.IsNaN(_lastNotifiedGainDb) ||
                    Math.Abs(_controller.GainDb - _lastNotifiedGainDb) > 0.05)
                {
                    _lastNotifiedGainDb = _controller.GainDb;
                    Notify();
                }
            }

            private void Notify()
            {
                _notifyStateChanged?.Invoke();
            }

            private static double MoveToward(double value, double target, double maxStep)
            {
                double delta = target - value;
                if (delta > maxStep)
                {
                    delta = maxStep;
                }
                else if (delta < -maxStep)
                {
                    delta = -maxStep;
                }
                return value + delta;
            }

            private static float Clamp01(float value)
            {
                if (value < 0.0f)
                {
                    return 0.0f;
                }
                if (value > 1.0f)
                {
                    return 1.0f;
                }
                return value;
            }
        }
    }
}
