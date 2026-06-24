using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;

internal static class Program
{
    private const string DefaultDeviceNameFilter = "AirPods";
    private static readonly Guid AudioSinkService = new("0000110b-0000-1000-8000-00805f9b34fb");
    private static readonly string InstallDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AirPodsConnector");
    private static readonly string LogPath = Path.Combine(InstallDirectory, "last-run.log");

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0].Equals("--keepalive", StringComparison.OrdinalIgnoreCase))
        {
            return args.Length >= 2 ? AudioKeepAlive.Run(args[1], InstallDirectory) : 2;
        }
        if (args.Length >= 1 && args[0].Equals("--stop-keepalive", StringComparison.OrdinalIgnoreCase))
        {
            AudioKeepAlive.Stop();
            return 0;
        }

        string deviceNameFilter = DefaultDeviceNameFilter;
        if (args.Length >= 2 && args[0].Equals("--device-name", StringComparison.OrdinalIgnoreCase))
        {
            deviceNameFilter = args[1].Trim();
            if (deviceNameFilter.Length == 0) return 2;
        }

        using var mutex = new Mutex(false, "Local\\AirPodsQuickConnectV2");
        try
        {
            if (!mutex.WaitOne(0)) return 0;
        }
        catch (AbandonedMutexException)
        {
            // The previous launcher ended unexpectedly; this invocation owns the mutex.
        }

        try
        {
            Directory.CreateDirectory(InstallDirectory);

            var activeEndpoint = AudioEndpoint.Find(deviceNameFilter, activeOnly: true);
            if (activeEndpoint is not null)
            {
                AudioEndpoint.SetAsDefault(activeEndpoint.Id);
                AudioKeepAlive.StartOrReplace(activeEndpoint.Id);
                WriteLog($"already connected; selected {activeEndpoint.Name} [{activeEndpoint.Id}]");
                return 0;
            }

            // This is the same driver-level request used by ToothTrayCli and by the
            // Bluetooth settings page. Toggling the registered A2DP service is not a
            // connection request and, on newer Windows builds, can return success while
            // leaving the audio endpoint unplugged.
            string reconnectResult = BluetoothAudioConnector.RequestReconnect(deviceNameFilter);
            AudioEndpoint? endpoint = WaitForActiveEndpoint(deviceNameFilter, TimeSpan.FromSeconds(12));

            int? disableResult = null;
            int? enableResult = null;
            if (endpoint is null)
            {
                // Compatibility fallback for older Bluetooth stacks. Recreate the A2DP
                // service, then send the real reconnect request again after its topology
                // has had time to reappear.
                using var device = BluetoothDevice.Open(deviceNameFilter);
                disableResult = device.SetServiceState(AudioSinkService, enabled: false);
                Thread.Sleep(300);
                enableResult = device.SetServiceState(AudioSinkService, enabled: true);
                Thread.Sleep(700);
                reconnectResult += "; fallback=" + BluetoothAudioConnector.RequestReconnect(deviceNameFilter);
                endpoint = WaitForActiveEndpoint(deviceNameFilter, TimeSpan.FromSeconds(20));
            }

            if (endpoint is null)
            {
                WriteLog($"failed; reconnect={reconnectResult}; A2DP disable={disableResult}, enable={enableResult}; no active audio endpoint");
                return 1;
            }

            AudioEndpoint.SetAsDefault(endpoint.Id);
            AudioKeepAlive.StartOrReplace(endpoint.Id);
            WriteLog($"connected; reconnect={reconnectResult}; A2DP disable={disableResult}, enable={enableResult}; selected {endpoint.Name} [{endpoint.Id}]");
            return 0;
        }
        catch (Exception ex)
        {
            WriteLog($"error: {ex}");
            return 1;
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
    }

    private static AudioEndpoint? WaitForActiveEndpoint(string deviceNameFilter, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        int reconnectAttempt = 0;
        while (stopwatch.Elapsed < timeout)
        {
            AudioEndpoint? endpoint = AudioEndpoint.Find(deviceNameFilter, activeOnly: true);
            if (endpoint is not null) return endpoint;

            // The request is asynchronous. Reissuing it occasionally is harmless and
            // helps adapters which discard the first request while waking the radio.
            if (++reconnectAttempt % 8 == 0)
                BluetoothAudioConnector.RequestReconnect(deviceNameFilter);
            Thread.Sleep(250);
        }
        return null;
    }

    private static void WriteLog(string message)
    {
        try
        {
            File.WriteAllText(LogPath, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
            // The launcher must remain silent even if diagnostics cannot be written.
        }
    }
}

internal static class BluetoothAudioConnector
{
    private const uint DeviceStateMaskAll = 0x0000000F;
    private const int ClsCtxAll = 23;
    private const uint KsPropertyTypeGet = 0x00000001;
    private const uint KsPropertyOneshotReconnect = 0;
    private static readonly Guid KsPropertySetBluetoothAudio = new("7fa06c40-b8f6-4c7e-8556-e8c33a12e54d");
    private static readonly Guid KsControlInterface = new("28F54685-06FD-11D2-B27A-00A0C9223196");

    public static string RequestReconnect(string namePart)
    {
        var bluetoothDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var enumerator = new MMDeviceEnumerator())
        {
            MMDeviceCollection endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.All, (DeviceState)DeviceStateMaskAll);
            foreach (MMDevice endpoint in endpoints)
            {
                try
                {
                    string name = endpoint.FriendlyName ?? string.Empty;
                    string deviceName = endpoint.DeviceFriendlyName ?? string.Empty;
                    if (!name.Contains(namePart, StringComparison.OrdinalIgnoreCase) &&
                        !deviceName.Contains(namePart, StringComparison.OrdinalIgnoreCase))
                        continue;

                    DeviceTopology topology = endpoint.DeviceTopology;
                    for (uint index = 0; index < topology.ConnectorCount; index++)
                    {
                        Connector connector = topology.GetConnector(index);
                        string connectedDeviceId;
                        try { connectedDeviceId = connector.ConnectedToDeviceId; }
                        catch { continue; }

                        if (connectedDeviceId.StartsWith(@"{2}.\\?\bth", StringComparison.OrdinalIgnoreCase))
                            bluetoothDeviceIds.Add(connectedDeviceId);
                    }
                }
                catch
                {
                    // Stale Bluetooth endpoints can disappear while being enumerated.
                }
            }
        }

        if (bluetoothDeviceIds.Count == 0) return "no matching Bluetooth audio topology";

        var results = new List<string>();
        var nativeEnumerator = (IMMDeviceEnumeratorNative)new MMDeviceEnumeratorComObject();
        try
        {
            foreach (string deviceId in bluetoothDeviceIds)
            {
                IMMDeviceNative? device = null;
                object? activated = null;
                try
                {
                    int getDeviceResult = nativeEnumerator.GetDevice(deviceId, out device);
                    if (getDeviceResult < 0 || device is null)
                    {
                        results.Add($"GetDevice=0x{getDeviceResult:X8}");
                        continue;
                    }

                    Guid interfaceId = KsControlInterface;
                    int activateResult = device.Activate(ref interfaceId, ClsCtxAll, IntPtr.Zero, out activated);
                    if (activateResult < 0 || activated is not IKsControl control)
                    {
                        results.Add($"Activate=0x{activateResult:X8}");
                        continue;
                    }

                    var property = new KsProperty
                    {
                        Set = KsPropertySetBluetoothAudio,
                        Id = KsPropertyOneshotReconnect,
                        Flags = KsPropertyTypeGet
                    };
                    int propertyResult = control.KsProperty(
                        ref property,
                        Marshal.SizeOf<KsProperty>(),
                        IntPtr.Zero,
                        0,
                        out _);
                    results.Add($"KsProperty=0x{propertyResult:X8}");
                }
                catch (Exception ex)
                {
                    results.Add(ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    if (activated is not null && Marshal.IsComObject(activated)) Marshal.FinalReleaseComObject(activated);
                    if (device is not null && Marshal.IsComObject(device)) Marshal.FinalReleaseComObject(device);
                }
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(nativeEnumerator);
        }

        return $"targets={bluetoothDeviceIds.Count}, {string.Join(", ", results)}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KsProperty
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [ComImport]
    [Guid("28F54685-06FD-11D2-B27A-00A0C9223196")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig]
        int KsProperty(ref KsProperty property, int propertyLength, IntPtr propertyData, int dataLength, out int bytesReturned);
        [PreserveSig]
        int KsMethod(IntPtr method, int methodLength, IntPtr methodData, int dataLength, out int bytesReturned);
        [PreserveSig]
        int KsEvent(IntPtr eventData, int eventLength, IntPtr eventBuffer, int dataLength, out int bytesReturned);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceNative
    {
        [PreserveSig]
        int Activate(ref Guid interfaceId, int classContext, IntPtr activationParameters, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        [PreserveSig]
        int OpenPropertyStore(int storageMode, out IntPtr properties);
        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig]
        int GetState(out uint state);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumeratorNative
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDeviceNative device);
        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDeviceNative device);
        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }
}

internal static class AudioKeepAlive
{
    private const string MutexName = "Local\\AirPodsAudioKeepAlive";
    private const string StopEventName = "Local\\AirPodsAudioKeepAliveStop";
    private const int RetryDelayMilliseconds = 1000;

    public static void StartOrReplace(string endpointId)
    {
        using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName);
        stopEvent.Set();
        WaitForExistingKeeper();
        stopEvent.Reset();

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) return;

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("--keepalive");
        startInfo.ArgumentList.Add(endpointId);
        Process.Start(startInfo);

        // Keep the named stop event alive long enough for the child to open it.
        Thread.Sleep(100);
    }

    public static void Stop()
    {
        using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName);
        stopEvent.Set();
        WaitForExistingKeeper();
        stopEvent.Reset();
    }

    private static void WaitForExistingKeeper()
    {
        try
        {
            using Mutex existing = Mutex.OpenExisting(MutexName);
            if (existing.WaitOne(2500)) existing.ReleaseMutex();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // No keeper is running.
        }
        catch (AbandonedMutexException)
        {
            // The old keeper has already exited.
        }
    }

    public static int Run(string endpointId, string installDirectory)
    {
        using var mutex = new Mutex(false, MutexName);
        try
        {
            if (!mutex.WaitOne(0)) return 0;
        }
        catch (AbandonedMutexException)
        {
            // Continue as the only keeper.
        }

        string logPath = Path.Combine(installDirectory, "keepalive.log");
        using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName);

        try
        {
            while (!stopEvent.WaitOne(0))
            {
                try
                {
                    RunWasapiStream(endpointId, stopEvent, logPath);
                }
                catch (Exception ex)
                {
                    WriteKeeperLog(logPath, $"retrying after audio error: {ex.Message}");
                }

                if (stopEvent.WaitOne(RetryDelayMilliseconds)) break;
            }
            return 0;
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
    }

    private static void RunWasapiStream(string endpointId, EventWaitHandle stopEvent, string logPath)
    {
        using var enumerator = new MMDeviceEnumerator();
        using MMDevice device = enumerator.GetDevice(endpointId);
        if (device.State != DeviceState.Active)
            throw new InvalidOperationException("AirPods audio endpoint is not active.");

        WaveFormat mixFormat = device.AudioClient.MixFormat;
        int sampleRate = mixFormat.SampleRate > 0 ? mixFormat.SampleRate : 48000;
        int channels = Math.Clamp(mixFormat.Channels, 1, 8);

        // A 16-bit LSB is approximately -90 dBFS. Sparse alternating impulses at
        // that level are below audibility, while still being non-zero so Bluetooth
        // drivers cannot optimize the keep-alive stream away.
        var provider = new MinimalSignalProvider(sampleRate, channels, impulsesPerSecond: 50);
        using var output = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 100);
        output.Init(provider);
        output.Play();
        WriteKeeperLog(logPath, $"active on {device.FriendlyName} [{endpointId}]; {sampleRate}Hz/{channels}ch; -90dBFS impulses at 50Hz");

        while (!stopEvent.WaitOne(250))
        {
            if (device.State != DeviceState.Active || output.PlaybackState == PlaybackState.Stopped)
                break;
        }

        output.Stop();
    }

    private static void WriteKeeperLog(string path, string message)
    {
        try
        {
            File.WriteAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never surface a window or stop the keeper.
        }
    }

    private sealed class MinimalSignalProvider : IWaveProvider
    {
        private readonly int _bytesPerFrame;
        private readonly int _framesPerImpulse;
        private long _frameCursor;
        private long _impulseCounter;

        public MinimalSignalProvider(int sampleRate, int channels, int impulsesPerSecond)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _bytesPerFrame = channels * sizeof(float);
            _framesPerImpulse = Math.Max(2, sampleRate / impulsesPerSecond);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            int frameCount = count / _bytesPerFrame;
            long remainder = _frameCursor % _framesPerImpulse;
            int firstImpulse = remainder == 0 ? 0 : (int)(_framesPerImpulse - remainder);

            for (int frame = firstImpulse; frame < frameCount; frame += _framesPerImpulse)
            {
                float sample = (_impulseCounter++ & 1) == 0
                    ? 1.0f / 32767.0f
                    : -1.0f / 32767.0f;
                int frameOffset = offset + frame * _bytesPerFrame;
                for (int channel = 0; channel < WaveFormat.Channels; channel++)
                {
                    BitConverter.TryWriteBytes(
                        buffer.AsSpan(frameOffset + channel * sizeof(float), sizeof(float)),
                        sample);
                }
            }

            _frameCursor += frameCount;
            return count;
        }
    }
}

internal sealed class BluetoothDevice : IDisposable
{
    private readonly IntPtr _radio;
    private BLUETOOTH_DEVICE_INFO _info;

    private BluetoothDevice(IntPtr radio, BLUETOOTH_DEVICE_INFO info)
    {
        _radio = radio;
        _info = info;
    }

    public static BluetoothDevice Open(string namePart)
    {
        var radioParameters = new BLUETOOTH_FIND_RADIO_PARAMS
        {
            dwSize = Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
        };

        IntPtr radioFind = NativeMethods.BluetoothFindFirstRadio(ref radioParameters, out IntPtr radio);
        if (radioFind == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No Bluetooth radio was found.");

        try
        {
            do
            {
                var search = new BLUETOOTH_DEVICE_SEARCH_PARAMS
                {
                    dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
                    fReturnAuthenticated = true,
                    fReturnRemembered = true,
                    fReturnUnknown = false,
                    fReturnConnected = true,
                    fIssueInquiry = false,
                    cTimeoutMultiplier = 2,
                    hRadio = radio
                };
                var info = new BLUETOOTH_DEVICE_INFO
                {
                    dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>()
                };

                IntPtr deviceFind = NativeMethods.BluetoothFindFirstDevice(ref search, ref info);
                if (deviceFind != IntPtr.Zero)
                {
                    try
                    {
                        do
                        {
                            bool nameMatches = !string.IsNullOrWhiteSpace(info.szName) &&
                                info.szName.Contains(namePart, StringComparison.OrdinalIgnoreCase);
                            if (nameMatches)
                            {
                                // Keep this radio handle; it is released by Dispose().
                                return new BluetoothDevice(radio, info);
                            }

                            info.dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>();
                        }
                        while (NativeMethods.BluetoothFindNextDevice(deviceFind, ref info));
                    }
                    finally
                    {
                        NativeMethods.BluetoothFindDeviceClose(deviceFind);
                    }
                }

                NativeMethods.CloseHandle(radio);
            }
            while (NativeMethods.BluetoothFindNextRadio(radioFind, out radio));
        }
        finally
        {
            NativeMethods.BluetoothFindRadioClose(radioFind);
        }

        throw new InvalidOperationException("The paired AirPods device was not found.");
    }

    public int SetServiceState(Guid service, bool enabled)
    {
        return NativeMethods.BluetoothSetServiceState(
            _radio,
            ref _info,
            ref service,
            enabled ? 1u : 0u);
    }

    public void Dispose()
    {
        if (_radio != IntPtr.Zero) NativeMethods.CloseHandle(_radio);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public int dwSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public int dwSize;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public int dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    private static class NativeMethods
    {
        [DllImport("BluetoothApis.dll", SetLastError = true)]
        public static extern IntPtr BluetoothFindFirstRadio(
            ref BLUETOOTH_FIND_RADIO_PARAMS parameters,
            out IntPtr radio);

        [DllImport("BluetoothApis.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BluetoothFindNextRadio(IntPtr find, out IntPtr radio);

        [DllImport("BluetoothApis.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BluetoothFindRadioClose(IntPtr find);

        [DllImport("BluetoothApis.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr BluetoothFindFirstDevice(
            ref BLUETOOTH_DEVICE_SEARCH_PARAMS parameters,
            ref BLUETOOTH_DEVICE_INFO info);

        [DllImport("BluetoothApis.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BluetoothFindNextDevice(IntPtr find, ref BLUETOOTH_DEVICE_INFO info);

        [DllImport("BluetoothApis.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BluetoothFindDeviceClose(IntPtr find);

        [DllImport("BluetoothApis.dll")]
        public static extern int BluetoothSetServiceState(
            IntPtr radio,
            ref BLUETOOTH_DEVICE_INFO info,
            ref Guid service,
            uint flags);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);
    }
}

internal sealed record AudioEndpoint(string Id, string Name)
{
    private const string RenderRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";
    private const string FriendlyNameProperty = "{a45c254e-df1c-4efd-8020-67d146a850e0},14";
    private const string DescriptionProperty = "{b3f8fa53-0004-438e-9003-51a46e139bfc},6";

    public static AudioEndpoint? Find(string namePart, bool activeOnly)
    {
        using RegistryKey localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? render = localMachine.OpenSubKey(RenderRegistryPath);
        if (render is null) return null;

        var matches = new List<(AudioEndpoint Endpoint, int State, int Rank)>();
        foreach (string keyName in render.GetSubKeyNames())
        {
            using RegistryKey? device = render.OpenSubKey(keyName);
            using RegistryKey? properties = device?.OpenSubKey("Properties");
            if (device is null || properties is null) continue;

            int state = Convert.ToInt32(device.GetValue("DeviceState", 0));
            if (activeOnly && state != 1) continue;

            string friendlyName = properties.GetValue(FriendlyNameProperty) as string ?? string.Empty;
            string description = properties.GetValue(DescriptionProperty) as string ?? string.Empty;
            string name = !string.IsNullOrWhiteSpace(friendlyName) ? friendlyName : description;
            if (!name.Contains(namePart, StringComparison.OrdinalIgnoreCase)) continue;

            int rank = name.Contains("Stereo", StringComparison.OrdinalIgnoreCase) || name.Contains("立体声") ? 0 : 1;
            matches.Add((new AudioEndpoint($"{{0.0.0.00000000}}.{keyName}", name), state, rank));
        }

        return matches
            .OrderBy(match => match.Rank)
            .ThenBy(match => match.State == 1 ? 0 : 1)
            .Select(match => match.Endpoint)
            .FirstOrDefault();
    }

    public static void SetAsDefault(string endpointId)
    {
        var policy = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            for (int role = 0; role <= 2; role++)
            {
                int result = policy.SetDefaultEndpoint(endpointId, role);
                Marshal.ThrowExceptionForHR(result);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(policy);
        }
    }

    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient { }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int defaultFormat, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int defaultPeriod, out long defaultValue, out long minimumValue);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, out IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public int PropertyId;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VariantType;
        [FieldOffset(8)] public IntPtr PointerValue;
    }
}
