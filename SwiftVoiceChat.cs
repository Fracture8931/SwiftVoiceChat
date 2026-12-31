using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Concentus;
using Concentus.Enums;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SwiftVoiceChat
{
    public class RingBuffer
    {
        private readonly float[] _buf = new float[48000];
        private int _head, _count;
        private readonly object _lock = new object();
        public bool Started;
        public void Write(float[] data, int count)
        {
            lock (_lock)
            {
                for (int i = 0; i < count; i++)
                {
                    if (_count >= _buf.Length) { _head = (_head + 1) % _buf.Length; _count--; }
                    _buf[(_head + _count) % _buf.Length] = data[i];
                    _count++;
                }
            }
        }
        public int Count { get { lock (_lock) { return _count; } } }
        public float Read()
        {
            lock (_lock)
            {
                if (_count == 0) return 0f;
                float v = _buf[_head];
                _head = (_head + 1) % _buf.Length;
                _count--;
                return v;
            }
        }
    }

    public class PeerVoiceProvider : ISampleProvider
    {
        public RingBuffer Buffer;
        public volatile float Gain = 1f;
        public volatile float Pan;
        public volatile bool Occluded;
        public volatile bool MuffleAll;
        public volatile float ReverbWet;
        public volatile float Level;
        public int JitterTarget = 2400;
        private float _lp;
        private readonly float[][] _combBuf = new float[4][];
        private readonly int[] _combIdx = new int[4];
        private static readonly int[] CombLen = { 1693, 1760, 1622, 1549 };
        private readonly float[][] _apBuf = new float[2][];
        private readonly int[] _apIdx = new int[2];
        private static readonly int[] ApLen = { 605, 480 };
        private readonly WaveFormat _format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public PeerVoiceProvider()
        {
            for (int i = 0; i < 4; i++) _combBuf[i] = new float[CombLen[i]];
            for (int i = 0; i < 2; i++) _apBuf[i] = new float[ApLen[i]];
        }
        public WaveFormat WaveFormat { get { return _format; } }
        private float Reverb(float x)
        {
            float wet = 0f;
            for (int i = 0; i < 4; i++)
            {
                var b = _combBuf[i];
                int idx = _combIdx[i];
                float y = b[idx];
                b[idx] = x + y * 0.84f;
                _combIdx[i] = (idx + 1) % b.Length;
                wet += y;
            }
            wet *= 0.25f;
            for (int i = 0; i < 2; i++)
            {
                var b = _apBuf[i];
                int idx = _apIdx[i];
                float y = b[idx];
                float o = -wet * 0.5f + y;
                b[idx] = wet + y * 0.5f;
                _apIdx[i] = (idx + 1) % b.Length;
                wet = o;
            }
            return wet;
        }
        public int Read(float[] buffer, int offset, int count)
        {
            if (Buffer == null || Plugin.Instance == null)
            {
                Level *= 0.96f;
                Array.Clear(buffer, offset, count);
                return count;
            }
            if (!Buffer.Started)
            {
                if (Buffer.Count >= JitterTarget) Buffer.Started = true;
                else { Level *= 0.96f; Array.Clear(buffer, offset, count); return count; }
            }
            if (Buffer.Count < 960) Buffer.Started = false;
            float pan = Plugin.MonoModeFlag ? 0f : Pan;
            float l = (float)Math.Cos((pan + 1) * Math.PI / 4) * Gain;
            float r = (float)Math.Sin((pan + 1) * Math.PI / 4) * Gain;
            float a = (Occluded || MuffleAll) ? 0.12f : 1f;
            float wetMix = ReverbWet;
            float peak = 0f;
            for (int i = 0; i < count; i += 2)
            {
                float s = Buffer.Read();
                _lp += a * (s - _lp);
                float v = (a >= 1f) ? s : _lp;
                if (wetMix > 0.001f) v = v * (1f - wetMix) + Reverb(v) * wetMix;
                buffer[offset + i] = v * l;
                if (i + 1 < count) buffer[offset + i + 1] = v * r;
                float av = Math.Abs(buffer[offset + i]);
                if (av > peak) peak = av;
            }
            Level = Math.Max(peak, Level * 0.96f);
            return count;
        }
    }

    // Feeds the mixer to a WASAPI client using the device's EXACT mix format
    // (rate / channels / encoding), so shared-mode Initialize accepts it.
    public class MixFormatProvider : IWaveProvider
    {
        private readonly ISampleProvider _src;
        private readonly WaveFormat _fmt;
        private float[] _tmp = new float[0];
        public MixFormatProvider(ISampleProvider src, WaveFormat fmt) { _src = src; _fmt = fmt; }
        public WaveFormat WaveFormat { get { return _fmt; } }
        public int Read(byte[] buffer, int offset, int count)
        {
            int frameSize = _fmt.BlockAlign;
            int frames = count / frameSize;
            int need = frames * 2;
            if (_tmp.Length < need) _tmp = new float[need];
            int got = _src.Read(_tmp, 0, need);
            int gotFrames = got / 2;
            int ch = _fmt.Channels;
            bool isFloat = _fmt.Encoding == WaveFormatEncoding.IeeeFloat;
            int bytesPerSample = _fmt.BitsPerSample / 8;
            for (int f = 0; f < frames; f++)
            {
                float l = 0f, r = 0f;
                if (f < gotFrames) { l = _tmp[f * 2]; r = _tmp[f * 2 + 1]; }
                int baseIdx = offset + f * frameSize;
                for (int c = 0; c < ch; c++)
                {
                    float v = ch == 1 ? (l + r) * 0.5f : (c == 0 ? l : (c == 1 ? r : 0f));
                    if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                    int idx = baseIdx + c * bytesPerSample;
                    if (isFloat)
                    {
                        var b = System.BitConverter.GetBytes(v);
                        System.Buffer.BlockCopy(b, 0, buffer, idx, 4);
                    }
                    else if (_fmt.BitsPerSample == 16)
                    {
                        short s = (short)(v * 32767f);
                        buffer[idx] = (byte)(s & 0xFF); buffer[idx + 1] = (byte)((s >> 8) & 0xFF);
                    }
                    else if (_fmt.BitsPerSample == 24)
                    {
                        int s = (int)(v * 8388607f);
                        buffer[idx] = (byte)(s & 0xFF); buffer[idx + 1] = (byte)((s >> 8) & 0xFF); buffer[idx + 2] = (byte)((s >> 16) & 0xFF);
                    }
                    else
                    {
                        int s = (int)(v * 2147483647f);
                        buffer[idx] = (byte)(s & 0xFF); buffer[idx + 1] = (byte)((s >> 8) & 0xFF); buffer[idx + 2] = (byte)((s >> 16) & 0xFF); buffer[idx + 3] = (byte)((s >> 24) & 0xFF);
                    }
                }
            }
            return frames * frameSize;
        }
    }

    // Raw WASAPI shared-mode render client: activates IAudioClient directly on
    // the endpoint (no NAudio WasapiOut). Tries the device mix format verbatim
    // first, then our own 48kHz float format with AUTOCONVERTPCM.
    public class RawWasapiPlayer : IDisposable
    {
        private const uint CLSCTX_ALL = 0x17;

        [System.Runtime.InteropServices.DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr pvReserved, int dwCoInit);
        [System.Runtime.InteropServices.DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr pv);

        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown), System.Runtime.InteropServices.Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        private interface IMMDeviceEnumerator
        {
            [System.Runtime.InteropServices.PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
            [System.Runtime.InteropServices.PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
            [System.Runtime.InteropServices.PreserveSig] int GetDevice([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown), System.Runtime.InteropServices.Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        private interface IMMDevice
        {
            [System.Runtime.InteropServices.PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.IUnknown)] out object intf);
            [System.Runtime.InteropServices.PreserveSig] int OpenPropertyStore(uint access, out IntPtr properties);
            [System.Runtime.InteropServices.PreserveSig] int GetId(out IntPtr id);
            [System.Runtime.InteropServices.PreserveSig] int GetState(out uint state);
        }

        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown), System.Runtime.InteropServices.Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
        private interface IAudioClient
        {
            [System.Runtime.InteropServices.PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, ref Guid sessionGuid);
            [System.Runtime.InteropServices.PreserveSig] int GetBufferSize(out uint bufferFrames);
            [System.Runtime.InteropServices.PreserveSig] int GetStreamLatency(out long latency);
            [System.Runtime.InteropServices.PreserveSig] int GetCurrentPadding(out int paddingFrames);
            [System.Runtime.InteropServices.PreserveSig] int GetService(ref Guid iid, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.IUnknown)] out object service);
            [System.Runtime.InteropServices.PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
            [System.Runtime.InteropServices.PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
            [System.Runtime.InteropServices.PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [System.Runtime.InteropServices.PreserveSig] int Start();
            [System.Runtime.InteropServices.PreserveSig] int Stop();
            [System.Runtime.InteropServices.PreserveSig] int Reset();
            [System.Runtime.InteropServices.PreserveSig] int SetEventHandle(IntPtr eventHandle);
        }

        [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown), System.Runtime.InteropServices.Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
        private interface IAudioRenderClient
        {
            [System.Runtime.InteropServices.PreserveSig] int GetBuffer(int numFrames, out IntPtr data);
            [System.Runtime.InteropServices.PreserveSig] int ReleaseBuffer(int numFrames, uint flags);
        }

        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        private static readonly Guid SubFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");
        private static readonly Guid SubPcm = new Guid("00000001-0000-0010-8000-00aa00389b71");

        public string ActiveDescription = "";
        private volatile bool _stop;
        private Thread _thread;
        private readonly System.Threading.ManualResetEvent _ready = new System.Threading.ManualResetEvent(false);
        private bool _started;
        private string _error = "";

        private class FmtInfo
        {
            public int Rate; public int Channels; public int Bits; public bool IsFloat;
        }

        private static FmtInfo ParseFormat(IntPtr p)
        {
            var f = new FmtInfo();
            short tag = System.Runtime.InteropServices.Marshal.ReadInt16(p, 0);
            f.Channels = System.Runtime.InteropServices.Marshal.ReadInt16(p, 2);
            f.Rate = System.Runtime.InteropServices.Marshal.ReadInt32(p, 4);
            f.Bits = System.Runtime.InteropServices.Marshal.ReadInt16(p, 14);
            if (tag == 3) f.IsFloat = true;
            else if (tag == 0xFFFE)
            {
                var subBytes = new byte[16];
                System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(p, 24), subBytes, 0, 16);
                var sub = new Guid(subBytes);
                f.IsFloat = sub == SubFloat;
            }
            return f;
        }

        private static IntPtr BuildFormat(int rate, int channels, bool extensible)
        {
            IntPtr p = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(extensible ? 40 : 18);
            for (int i = 0; i < (extensible ? 40 : 18); i++) System.Runtime.InteropServices.Marshal.WriteByte(p, i, 0);
            System.Runtime.InteropServices.Marshal.WriteInt16(p, 0, (short)(extensible ? unchecked((short)0xFFFE) : 3));
            System.Runtime.InteropServices.Marshal.WriteInt16(p, 2, (short)channels);
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 4, rate);
            System.Runtime.InteropServices.Marshal.WriteInt32(p, 8, rate * channels * 4);
            System.Runtime.InteropServices.Marshal.WriteInt16(p, 12, (short)(channels * 4));
            System.Runtime.InteropServices.Marshal.WriteInt16(p, 14, 32);
            if (extensible)
            {
                System.Runtime.InteropServices.Marshal.WriteInt16(p, 16, 22);
                System.Runtime.InteropServices.Marshal.WriteInt16(p, 18, 32);
                System.Runtime.InteropServices.Marshal.WriteInt32(p, 20, 0x3); // FL+FR
                var g = SubFloat.ToByteArray();
                System.Runtime.InteropServices.Marshal.Copy(g, 0, IntPtr.Add(p, 24), 16);
            }
            return p;
        }

        public bool Start(string deviceId, ISampleProvider source, out string error)
        {
            _stop = false;
            _ready.Reset();
            _thread = new Thread(() => Run(deviceId, source)) { IsBackground = true, Name = "SwiftVoiceChat-WASAPI" };
            _thread.Start();
            _ready.WaitOne(4000);
            error = _started ? "" : (_error.Length > 0 ? _error : "timeout");
            return _started;
        }

        private void Run(string deviceId, ISampleProvider source)
        {
            IAudioClient client = null;
            IAudioRenderClient render = null;
            try
            {
                CoInitializeEx(IntPtr.Zero, 0); // MTA; ignore RPC_E_CHANGED_MODE
                object enumObj = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
                var enumerator = (IMMDeviceEnumerator)enumObj;
                IMMDevice device;
                int hr;
                if (deviceId != null) hr = enumerator.GetDevice(deviceId, out device);
                else hr = enumerator.GetDefaultAudioEndpoint(0, 1, out device);
                if (hr < 0 || device == null) { _error = "GetDevice hr=0x" + hr.ToString("X8"); _ready.Set(); return; }
                object clientObj;
                var iid = IID_IAudioClient;
                hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out clientObj);
                if (hr < 0 || clientObj == null) { _error = "Activate hr=0x" + hr.ToString("X8"); _ready.Set(); return; }
                client = (IAudioClient)clientObj;

                // --- attempt 1: mix format verbatim ---
                IntPtr mixPtr;
                hr = client.GetMixFormat(out mixPtr);
                if (hr < 0) { _error = "GetMixFormat hr=0x" + hr.ToString("X8"); _ready.Set(); return; }
                var mixFmt = ParseFormat(mixPtr);
                var session = Guid.Empty;
                hr = client.Initialize(0, 0, 500000, 0, mixPtr, ref session);
                string mode = "mix format verbatim";
                FmtInfo activeFmt = mixFmt;
                ISampleProvider feed = source;
                if (mixFmt.Rate != 48000) feed = new WdlResamplingSampleProvider(source, mixFmt.Rate);
                CoTaskMemFree(mixPtr);

                // --- attempt 2: own format + AUTOCONVERTPCM ---
                if (hr < 0)
                {
                    IntPtr own = BuildFormat(48000, 2, false);
                    hr = client.Initialize(0, 0x80000000 | 0x08000000, 500000, 0, own, ref session);
                    if (hr >= 0)
                    {
                        mode = "own format + AUTOCONVERTPCM";
                        activeFmt = new FmtInfo { Rate = 48000, Channels = 2, Bits = 32, IsFloat = true };
                        feed = source;
                    }
                    CoTaskMemFree(own);
                }
                // --- attempt 3: extensible own format + AUTOCONVERTPCM ---
                if (hr < 0)
                {
                    IntPtr own = BuildFormat(48000, 2, true);
                    hr = client.Initialize(0, 0x80000000 | 0x08000000, 500000, 0, own, ref session);
                    if (hr >= 0)
                    {
                        mode = "extensible own format + AUTOCONVERTPCM";
                        activeFmt = new FmtInfo { Rate = 48000, Channels = 2, Bits = 32, IsFloat = true };
                        feed = source;
                    }
                    CoTaskMemFree(own);
                }
                if (hr < 0) { _error = "Initialize hr=0x" + hr.ToString("X8"); _ready.Set(); return; }

                var iidRender = IID_IAudioRenderClient;
                object renderObj;
                hr = client.GetService(ref iidRender, out renderObj);
                if (hr < 0 || renderObj == null) { _error = "GetService(Render) hr=0x" + hr.ToString("X8"); _ready.Set(); return; }
                render = (IAudioRenderClient)renderObj;
                uint bufferFrames;
                client.GetBufferSize(out bufferFrames);
                ActiveDescription = mode + " (" + activeFmt.Rate + "Hz " + activeFmt.Channels + "ch " + (activeFmt.IsFloat ? "float" : "pcm") + activeFmt.Bits + ")";
                hr = client.Start();
                if (hr < 0) { _error = "Client Start hr=0x" + hr.ToString("X8"); _ready.Set(); return; }
                _started = true;
                _ready.Set();

                int frameSize = activeFmt.Channels * (activeFmt.Bits / 8);
                var floatBuf = new float[0];
                var byteBuf = new byte[0];
                while (!_stop)
                {
                    int padding;
                    if (client.GetCurrentPadding(out padding) < 0) break;
                    int avail = (int)bufferFrames - padding;
                    if (avail <= 0) { Thread.Sleep(5); continue; }
                    int need = avail * 2;
                    if (floatBuf.Length < need) floatBuf = new float[need];
                    int got = feed.Read(floatBuf, 0, need);
                    IntPtr data;
                    if (render.GetBuffer(avail, out data) < 0) { Thread.Sleep(5); continue; }
                    int bytes = avail * frameSize;
                    if (byteBuf.Length < bytes) byteBuf = new byte[bytes];
                    ConvertWrite(floatBuf, got / 2, avail, activeFmt, byteBuf);
                    System.Runtime.InteropServices.Marshal.Copy(byteBuf, 0, data, bytes);
                    render.ReleaseBuffer(avail, 0);
                    Thread.Sleep(3);
                }
                try { client.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                if (!_started) { _error = ex.GetType().Name + ": " + ex.Message; _ready.Set(); }
            }
            finally
            {
                if (render != null) try { System.Runtime.InteropServices.Marshal.ReleaseComObject(render); } catch { }
                if (client != null) try { System.Runtime.InteropServices.Marshal.ReleaseComObject(client); } catch { }
            }
        }

        private static void ConvertWrite(float[] src, int srcFrames, int frames, FmtInfo fmt, byte[] buffer)
        {
            int ch = fmt.Channels;
            int bytesPerSample = fmt.Bits / 8;
            int frameSize = ch * bytesPerSample;
            for (int f = 0; f < frames; f++)
            {
                float l = 0f, r = 0f;
                if (f < srcFrames) { l = src[f * 2]; r = src[f * 2 + 1]; }
                int baseIdx = f * frameSize;
                for (int c = 0; c < ch; c++)
                {
                    float v = ch == 1 ? (l + r) * 0.5f : (c == 0 ? l : (c == 1 ? r : 0f));
                    if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                    int idx = baseIdx + c * bytesPerSample;
                    if (fmt.IsFloat)
                    {
                        var b = BitConverter.GetBytes(v);
                        Buffer.BlockCopy(b, 0, buffer, idx, 4);
                    }
                    else if (fmt.Bits == 16)
                    {
                        short s = (short)(v * 32767f);
                        buffer[idx] = (byte)(s & 0xFF); buffer[idx + 1] = (byte)((s >> 8) & 0xFF);
                    }
                    else if (fmt.Bits == 24)
                    {
                        int s = (int)(v * 8388607f);
                        buffer[idx] = (byte)(s & 0xFF); buffer[idx + 1] = (byte)((s >> 8) & 0xFF); buffer[idx + 2] = (byte)((s >> 16) & 0xFF);
                    }
                    else
                    {
                        int s = (int)(v * 2147483647f);
                        buffer[idx] = (byte)(s & 0xFF); buffer[idx + 1] = (byte)((s >> 8) & 0xFF); buffer[idx + 2] = (byte)((s >> 16) & 0xFF); buffer[idx + 3] = (byte)((s >> 24) & 0xFF);
                    }
                }
            }
        }

        public void Dispose()
        {
            _stop = true;
            if (_thread != null) { _thread.Join(1500); _thread = null; }
        }
    }

    [BepInPlugin("muse.swiftvoicechat", "SwiftVoiceChat", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        public static Plugin Instance;

        private const int RelayPort = 2470;
        internal const string SecretRpcName = "SwiftVoiceChatSecret";
        private ConfigEntry<string> _secret;
        // Secret a client received from its server over the game connection.
        private static volatile string _serverSecret;
        private static volatile bool _serverSecretDirty;
        private bool _secretEnsured;
        private ZRoutedRpc _rpcBoundInstance;
        private ConfigEntry<int> _relayPortCfg;
        // Effective relay port: the [Relay] Port cfg when set to a sane value,
        // else the built-in default. Used for BOTH the relay bind (server) and
        // the client connect, so server and clients must carry the same value.
        private int RelayPortNow
        {
            get
            {
                int p = _relayPortCfg != null ? _relayPortCfg.Value : RelayPort;
                return (p >= 1 && p <= 65535) ? p : RelayPort;
            }
        }
        private ConfigEntry<int> _micIndex;
        private ConfigEntry<float> _micGain;
        private ConfigEntry<float> _gateDb;
        private ConfigEntry<string> _txMode;
        private ConfigEntry<float> _vaDb;
        private ConfigEntry<bool> _autoGain;
        private ConfigEntry<int> _outIndex;
        private const string EngineMode = "WaveOut"; // build-time: "Wasapi" or "WaveOut"
        private ConfigEntry<float> _fullRange;
        private ConfigEntry<float> _hearRange;
        private ConfigEntry<bool> _occlusion;
        private ConfigEntry<float> _occludedVolume;
        private ConfigEntry<bool> _underwaterMuffle;
        private ConfigEntry<bool> _reverbEnabled;
        private ConfigEntry<float> _reverbMix;
        private ConfigEntry<bool> _showIndicators;
        private ConfigEntry<float> _listX;
        private ConfigEntry<float> _listY;
        private ConfigEntry<float> _iconOffX;
        private ConfigEntry<float> _iconOffY;
        private bool _dragList;
        private bool _dragIcon;
        private Vector2 _dragIconStart;
        private Vector2 _dragIconBase;
        private Vector2 _dragOff;
        private ConfigEntry<string> _playerVolumes;
        private ConfigEntry<string> _mutedPlayers;
        private ConfigEntry<float> _masterVolume;
        private ConfigEntry<bool> _micNoiseSupp;
        private ConfigEntry<bool> _rnNoise;
        private ConfigEntry<bool> _monoMode;
        internal static volatile bool MonoModeFlag;
        private ConfigEntry<Key> _keyPanel;
        private ConfigEntry<Key> _keyTalk;
        private ConfigEntry<Key> _keyToggle;
        private ConfigEntry<Key> _keyAnnounce;
        private ConfigEntry<Key> _keyMute;
        private IntPtr _rnState = IntPtr.Zero;
        private bool _rnFailed;
        private readonly float[] _rnIn = new float[480];
        private readonly float[] _rnOut = new float[480];
        private float _nsFloor = 0.004f, _nsEnv, _nsGain = 1f, _nsHpX, _nsHpY, _nsLp;
        private readonly float[] _nsBuf = new float[960];
        private Vector2 _panelScroll;
        private ConfigEntry<bool> _loopback;

        [System.Runtime.InteropServices.DllImport("kernel32", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);
        [System.Runtime.InteropServices.DllImport("rnnoise", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private static extern IntPtr rnnoise_create(IntPtr model);
        [System.Runtime.InteropServices.DllImport("rnnoise", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private static extern void rnnoise_destroy(IntPtr st);
        [System.Runtime.InteropServices.DllImport("rnnoise", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private static extern int rnnoise_get_frame_size();
        [System.Runtime.InteropServices.DllImport("rnnoise", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private static extern float rnnoise_process_frame(IntPtr st, float[] outBuf, float[] inBuf);
        [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "waveOutGetNumDevs")]
        private static extern uint WaveOutNumDevs();
        [System.Runtime.InteropServices.DllImport("winmm.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern uint waveOutGetDevCaps(uint uDeviceID, out WaveOutCaps caps, uint cbCaps);
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct WaveOutCaps
        {
            public ushort wMid; public ushort wPid; public uint vDriverVersion;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats; public ushort wChannels; public ushort wReserved1; public uint dwSupport;
        }
        private UdpClient _udp;
        private Thread _rxThread;
        private volatile bool _running;
        private string _myName;
        private WaveInEvent _mic;
        private IWavePlayer _out;
        private RawWasapiPlayer _rawOut;
        private readonly ConcurrentDictionary<string, float> _announceUntil = new ConcurrentDictionary<string, float>();
        private float _selfTxAt = -100f; // latest time I was audibly transmitting (touched in OnGUI only); keeps my own row up while I am talking
        private MixingSampleProvider _mixer;
        private IOpusEncoder _encoder;
        private readonly ConcurrentDictionary<string, RingBuffer> _buffers = new ConcurrentDictionary<string, RingBuffer>();
        private readonly ConcurrentDictionary<string, IOpusDecoder> _decoders = new ConcurrentDictionary<string, IOpusDecoder>();
        private readonly ConcurrentDictionary<string, int> _lastSeq = new ConcurrentDictionary<string, int>();
        private readonly ConcurrentDictionary<string, float> _lastHeard = new ConcurrentDictionary<string, float>();
        private readonly ConcurrentDictionary<string, int[]> _lossStats = new ConcurrentDictionary<string, int[]>();
        private readonly Dictionary<string, PeerVoiceProvider> _peers = new Dictionary<string, PeerVoiceProvider>();
        private readonly Dictionary<string, float> _volumes = new Dictionary<string, float>();
        private readonly HashSet<string> _muted = new HashSet<string>();
        private bool _toggleOn, _mutedSelf;
        private volatile float _micDb = -80f;
        private string _noticeText;
        private float _noticeUntil;
        private Color _noticeColor = Color.white;
        private bool _prevToggle, _prevMuted;
        private Font _gameFont;
        private volatile bool _micHot;
        private Texture2D _whiteTex;
        private float _gateHoldUntil, _vaHoldUntil, _autoGainMul = 1f;
        private float _helloTimer, _peerTimer, _statsTimer;
        private readonly short[] _pcmShort = new short[960];
        private readonly float[] _pcmFloat = new float[960];
        private int _pcmFill;
        private ushort _txSeq;
        private readonly object _micLock = new object();

        private bool _panelOpen, _micDropOpen, _outDropOpen;
        internal static bool PanelOpenFlag;

        private bool _cursorAcquired;
        private CursorLockMode _savedCursorLock;
        private bool _savedCursorRequested;
        private bool _savedCursorVisible;
        private bool _savedHardwareCursorVisible;

        private void SetPanelOpen(bool open)
        {
            _panelOpen = open;
            PanelOpenFlag = open;
            if (open)
            {
                RefreshDeviceLists();
                AcquirePanelCursor();
            }
            else
            {
                ReleasePanelCursor();
            }
        }

        // Cursor handling while the panel is open mirrors BepInEx
        // ConfigurationManager's NativeCursor_WindowOverride, which is
        // known to work in this game: for as long as the panel is open,
        // the game's own cursor drivers (GameCamera.UpdateMouseCapture,
        // Menu.UpdateCursor, FejdStartup.UpdateCursor) are suppressed by
        // a Harmony prefix (PatchPanelCursorOverride below) and the
        // freed cursor is applied in their place. The 1.0.0 approach -
        // writing cursor state from this plugin's own LateUpdate every
        // frame - races GameCamera.LateUpdate, which calls
        // UpdateMouseCapture after it and re-captures the mouse, so the
        // cursor never actually freed up on the real client.
        private void AcquirePanelCursor()
        {
            if (!_cursorAcquired)
            {
                try
                {
                    _savedCursorLock = ZCursor.LockState;
                    _savedCursorRequested = ZCursor.IsRequested;
                    _savedCursorVisible = ZCursor.IsVisible;
                    _savedHardwareCursorVisible = Cursor.visible;
                }
                catch { }
                _cursorAcquired = true;
            }
            ApplyPanelCursor();
        }

        internal void ApplyPanelCursor()
        {
            if (!_panelOpen || !Application.isFocused) return;
            try
            {
                ZCursor.LockState = CursorLockMode.None;
                if (ZInput.instance != null) ZCursor.Show();
                else Cursor.visible = true;
            }
            catch { }
        }

        private void ReleasePanelCursor()
        {
            if (!_cursorAcquired) return;
            _cursorAcquired = false;
            // Hand cursor control back by re-running the cursor logic of
            // the scene that is actually current (again mirroring
            // ConfigurationManager's ReleaseWindowCursor) instead of
            // blindly restoring the saved values.
            try
            {
                if (ZInput.instance != null)
                {
                    var cam = GameCamera.instance;
                    if (cam != null)
                    {
                        cam.UpdateMouseCapture();
                        var menu = Menu.instance;
                        if (menu != null && InvokeBoolMethod(menu, "IsActive"))
                            InvokeNamedMethod(menu, "UpdateCursor");
                        return;
                    }
                    var fejd = FejdStartup.instance;
                    if (fejd != null)
                    {
                        InvokeNamedMethod(fejd, "UpdateCursor");
                        return;
                    }
                    var menu2 = Menu.instance;
                    if (menu2 != null && InvokeBoolMethod(menu2, "IsActive"))
                    {
                        InvokeNamedMethod(menu2, "UpdateCursor");
                        return;
                    }
                    ZCursor.LockState = _savedCursorLock;
                    InvokeNamedMethod(typeof(ZCursor), "SetRequested", _savedCursorRequested);
                    InvokeNamedMethod(typeof(ZCursor), "SetVisible", _savedCursorVisible);
                }
                else
                {
                    ZCursor.LockState = _savedCursorLock;
                    Cursor.visible = _savedHardwareCursorVisible;
                }
            }
            catch { }
        }

        private static void InvokeNamedMethod(object target, string name)
        {
            try
            {
                var m = AccessTools.Method(target.GetType(), name);
                if (m != null) m.Invoke(m.IsStatic ? null : target, null);
            }
            catch { }
        }

        private static void InvokeNamedMethod(Type type, string name, bool arg)
        {
            try
            {
                var m = AccessTools.Method(type, name);
                if (m != null) m.Invoke(null, new object[] { arg });
            }
            catch { }
        }

        private static bool InvokeBoolMethod(object target, string name)
        {
            try
            {
                var m = AccessTools.Method(target.GetType(), name);
                if (m == null) return false;
                var r = m.Invoke(m.IsStatic ? null : target, null);
                return r is bool && (bool)r;
            }
            catch { return false; }
        }
        private string[] _micNames = new string[0];
        private MMDeviceCollection _outDevCache;
        private string[] _outNames = new string[0];
        private Rect _panelRect = new Rect(60, 40, 620, 820);
        private GUIStyle _panelStyle;
        private GUISkin _panelSkin;
        private GUIStyle PanelStyle()
        {
            if (_panelStyle == null)
            {
                var tex = new Texture2D(1, 1);
                tex.SetPixel(0, 0, new Color(0.10f, 0.10f, 0.12f, 1f));
                tex.Apply();
                _panelStyle = new GUIStyle(GUI.skin.window);
                _panelStyle.normal.background = tex;
                _panelStyle.onNormal.background = tex;
                _panelStyle.normal.textColor = Color.white;
            }
            return _panelStyle;
        }
        private GUISkin PanelSkin()
        {
            if (_panelSkin == null)
            {
                _panelSkin = Instantiate(GUI.skin);
                _panelSkin.label.fontSize = 15;
                _panelSkin.button.fontSize = 15;
                _panelSkin.toggle.fontSize = 15;
                _panelSkin.textField.fontSize = 15;
                _panelSkin.window.fontSize = 16;
                _panelSkin.label.normal.textColor = Color.white;
            }
            return _panelSkin;
        }
        private Vector2 _micScroll, _outScroll, _peerScroll;

        private void Awake()
        {
            Instance = this;
            new Harmony("muse.swiftvoicechat").PatchAll();
            _secret = Config.Bind("Relay", "Secret", "", "SERVER ONLY: the relay secret. Leave empty - the server generates a random secret on first start, saves it here, and hands it to every player who joins, over the game connection. Clients receive it automatically and ignore this value. Set it by hand only if you want a fixed secret.");
            _relayPortCfg = Config.Bind("Relay", "Port", 2470, "UDP port of the voice relay (bind on the server, destination on clients). MUST be the same value on the server and every client, or voice chat will not connect.");
            _micIndex = Config.Bind("Mic", "DeviceIndex", -1, "Mic device index (see [MicDevice] list in the BepInEx log, or use the F8 panel).");
            _micGain = Config.Bind("Mic", "Gain", 1.0f, "Microphone gain.");
            _gateDb = Config.Bind("Mic", "NoiseGateDb", -50f, "Noise gate: frames quieter than this (dBFS) are not sent.");
            _txMode = Config.Bind("Mic", "TransmitMode", "Toggle", "PushToTalk / Toggle / VoiceActivation / OpenMic / Announce. Keys are assigned in the [Keys] section.");
            _vaDb = Config.Bind("Mic", "VoiceActivationDb", -42f, "Voice activation threshold (dBFS).");
            _autoGain = Config.Bind("Mic", "AutoGain", false, "Automatic microphone gain toward -18 dBFS.");
            _outIndex = Config.Bind("Playback", "DeviceIndex", -1, "Output device index (see [OutDevice] list in the BepInEx log, or use the F8 panel).");
            _monoMode = Config.Bind("Playback", "MonoMode", false, "Mono receive mode: no left/right panning, all voices centered in both ears (distance volume, occlusion and reverb still apply).");
            MonoModeFlag = _monoMode.Value;
            _fullRange = Config.Bind("Voice", "FullVolumeRange", 10f, "Full volume within this distance (m).");
            _hearRange = Config.Bind("Voice", "HearingRange", 80f, "Silent beyond this distance (m).");
            _occlusion = Config.Bind("Voice", "Occlusion", true, "Muffle voices behind walls.");
            _occludedVolume = Config.Bind("Voice", "OccludedVolume", 0.7f, "Volume multiplier when occluded.");
            _underwaterMuffle = Config.Bind("Voice", "UnderwaterMuffle", true, "Muffle all voices while your head is underwater.");
            _reverbEnabled = Config.Bind("Voice", "ReverbIndoors", false, "Light reverb while indoors/in shelter.");
            _reverbMix = Config.Bind("Voice", "ReverbMix", 0.25f, "Reverb wet mix.");
            _showIndicators = Config.Bind("UI", "ShowIndicators", true, "Show speaking indicators.");
            _listX = Config.Bind("UI", "ListX", 12f, "Hearing list position X (drag the sample rows in the F8 panel).");
            _listY = Config.Bind("UI", "ListY", 12f, "Hearing list position Y (drag the sample rows in the F8 panel).");
            _iconOffX = Config.Bind("UI", "IconOffsetX", 0f, "Overhead speaking icon offset X in pixels (drag the preview in the F8 panel).");
            _iconOffY = Config.Bind("UI", "IconOffsetY", 0f, "Overhead speaking icon offset Y in pixels (drag the preview in the F8 panel).");
            _playerVolumes = Config.Bind("Players", "Volumes", "", "Per-player volume: Name=1.0;Name2=0.5");
            _mutedPlayers = Config.Bind("Players", "Muted", "", "Muted players: Name1;Name2");
            _micNoiseSupp = Config.Bind("Mic", "NoiseSuppress", false, "Light white-noise suppression on YOUR microphone input (sender side).");
            _rnNoise = Config.Bind("Mic", "RNNoise", false, "RNNoise AI noise suppression on YOUR microphone (sender side; needs rnnoise.dll next to SwiftVoiceChat.dll). Overrides the light suppressor.");
            _masterVolume = Config.Bind("Voice", "MasterVolume", 1.0f, "Master receive volume for all players.");
            _loopback = Config.Bind("Debug", "LoopbackTest", false, "Hear your own voice through the encode/decode path.");
            _keyPanel = Config.Bind("Keys", "Panel", Key.F8, "Open/close the settings panel.");
            _keyTalk = Config.Bind("Keys", "Talk", Key.B, "Push-to-talk key: hold to talk (PushToTalk mode; momentary override in Toggle mode).");
            _keyToggle = Config.Bind("Keys", "ToggleTalk", Key.F10, "Toggle mic on/off (Toggle transmit mode).");
            _keyAnnounce = Config.Bind("Keys", "Announce", Key.N, "Hold to announce to everyone, ignoring distance.");
            _keyMute = Config.Bind("Keys", "Mute", Key.F11, "Toggle self mute.");
            ParsePlayerConfig();
            _whiteTex = new Texture2D(1, 1);
            _whiteTex.SetPixel(0, 0, Color.white);
            _whiteTex.Apply();
            Logger.LogInfo("SwiftVoiceChat loaded.");
        }

        private void ParsePlayerConfig()
        {
            _volumes.Clear();
            foreach (var part in (_playerVolumes.Value ?? "").Split(';'))
            {
                var kv = part.Split('=');
                if (kv.Length == 2 && float.TryParse(kv[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                    _volumes[kv[0].Trim()] = v;
            }
            _muted.Clear();
            foreach (var part in (_mutedPlayers.Value ?? "").Split(';'))
                if (!string.IsNullOrWhiteSpace(part)) _muted.Add(part.Trim());
        }

        private void SavePlayerConfig()
        {
            var sb = new StringBuilder();
            foreach (var kv in _volumes) sb.Append(kv.Key).Append('=').Append(kv.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
            _playerVolumes.Value = sb.ToString();
            _mutedPlayers.Value = string.Join(";", _muted);
            Config.Save();
        }

        private void OnDestroy()
        {
            _running = false;
            if (_rnState != IntPtr.Zero) { try { rnnoise_destroy(_rnState); } catch { } _rnState = IntPtr.Zero; }
            try { _mic?.StopRecording(); _mic?.Dispose(); } catch { }
            try { _out?.Stop(); _out?.Dispose(); } catch { }
            try { _udp?.Close(); } catch { }
        }

        private bool InWorld()
        {
            return Player.m_localPlayer != null && ZNet.instance != null;
        }

        private void RefreshDeviceLists() { RefreshDeviceLists(false); }

        // Device enumeration (MMDevice) is slow, so it runs once and is cached;
        // the F8 panel reuses the cache and offers a manual refresh button.
        private void RefreshDeviceLists(bool force)
        {
            if (!force && _micNames.Length > 0 && _outNames.Length > 0) return;
            var mics = new List<string>();
            for (int i = 0; i < WaveInEvent.DeviceCount; i++)
            {
                var cap = WaveInEvent.GetCapabilities(i);
                mics.Add(cap.ProductName);
                Logger.LogInfo("[MicDevice] " + i + ": " + cap.ProductName);
            }
            _micNames = mics.ToArray();
            var outs = new List<string>();
            var en = new MMDeviceEnumerator();
            var list = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            _outDevCache = list;
            for (int i = 0; i < list.Count; i++)
            {
                outs.Add(list[i].FriendlyName);
                Logger.LogInfo("[OutDevice] " + i + ": " + list[i].FriendlyName);
            }
            _outNames = outs.ToArray();
        }

        private void StartMic()
        {
            try { _mic?.StopRecording(); _mic?.Dispose(); } catch { }
            _mic = new WaveInEvent
            {
                DeviceNumber = _micIndex.Value,
                WaveFormat = new WaveFormat(48000, 16, 1),
                BufferMilliseconds = 20,
                NumberOfBuffers = 4
            };
            _mic.DataAvailable += OnMicData;
            _mic.StartRecording();
        }

        private IWavePlayer TryWasapi(MMDevice device)
        {
            var o = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
            o.Init(_mixer);
            o.Play();
            return o;
        }

        private IWavePlayer TryWasapiMixFormat(MMDevice device, bool eventSync)
        {
            var mix = device.AudioClient.MixFormat;
            ISampleProvider srcp = _mixer;
            if (mix.SampleRate != 48000) srcp = new WdlResamplingSampleProvider(srcp, mix.SampleRate);
            var o = new WasapiOut(device, AudioClientShareMode.Shared, eventSync, 50);
            if (mix.Encoding == WaveFormatEncoding.Pcm && mix.BitsPerSample == 16)
                o.Init(new SampleToWaveProvider16(srcp));
            else
                o.Init(srcp);
            o.Play();
            return o;
        }

        private void StartOutput()
        {
            try { _out?.Stop(); _out?.Dispose(); } catch { }
            _out = null;
            try { _rawOut?.Dispose(); } catch { }
            _rawOut = null;
            var en = new MMDeviceEnumerator();
            MMDevice selected;
            if (_outIndex.Value >= 0)
            {
                var list = _outDevCache ?? en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                _outDevCache = list;
                selected = _outIndex.Value < list.Count ? list[_outIndex.Value] : en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
            else selected = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var devices = new List<MMDevice> { selected };
            var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (def.ID != selected.ID) devices.Add(def);
            if (EngineMode == "WaveOut") devices.Clear();
            if (EngineMode == "Wasapi")
            {
                foreach (var dev in devices)
                {
                    var player = new RawWasapiPlayer();
                    string rerr;
                    if (player.Start(dev.ID, _mixer, out rerr))
                    {
                        _rawOut = player;
                        Logger.LogInfo("Output started (RawWASAPI " + player.ActiveDescription + "): " + dev.FriendlyName);
                        return;
                    }
                    Logger.LogWarning("RawWASAPI failed on " + dev.FriendlyName + ": " + rerr);
                    player.Dispose();
                }
                Logger.LogError("RawWASAPI failed on all devices.");
                return;
            }
            foreach (var dev in devices)
            {
                try
                {
                    var mix = dev.AudioClient.MixFormat;
                    Logger.LogInfo("Trying exact mix format on " + dev.FriendlyName + ": " + mix.SampleRate + "Hz " + mix.Channels + "ch " + mix.Encoding + " " + mix.BitsPerSample + "bit");
                    ISampleProvider rs = _mixer;
                    if (mix.SampleRate != 48000) rs = new WdlResamplingSampleProvider(rs, mix.SampleRate);
                    var eo = new WasapiOut(dev, AudioClientShareMode.Shared, true, 50);
                    eo.Init(new MixFormatProvider(rs, mix));
                    eo.Play();
                    _out = eo;
                    Logger.LogInfo("Output started (WasapiOut exact mix format): " + dev.FriendlyName);
                    return;
                }
                catch (Exception ex) { Logger.LogWarning("Exact mix format failed on " + dev.FriendlyName + ": " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8")); }
                try { _out = TryWasapi(dev); Logger.LogInfo("Output started (WasapiOut): " + dev.FriendlyName); return; }
                catch (Exception ex) { Logger.LogWarning("WasapiOut failed on " + dev.FriendlyName + ": " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8")); }
                try { var po = new WasapiOut(dev, AudioClientShareMode.Shared, false, 50); po.Init(_mixer); po.Play(); _out = po; Logger.LogInfo("Output started (WasapiOut polling): " + dev.FriendlyName); return; }
                catch (Exception ex) { Logger.LogWarning("WasapiOut polling failed on " + dev.FriendlyName + ": " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8")); }
                try { _out = TryWasapiMixFormat(dev, true); Logger.LogInfo("Output started (WasapiOut mix-format): " + dev.FriendlyName); return; }
                catch (Exception ex) { Logger.LogWarning("WasapiOut mix-format failed on " + dev.FriendlyName + ": " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8")); }
                try { _out = TryWasapiMixFormat(dev, false); Logger.LogInfo("Output started (WasapiOut mix-format, polling): " + dev.FriendlyName); return; }
                catch (Exception ex) { Logger.LogWarning("WasapiOut polling failed on " + dev.FriendlyName + ": " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8")); }
            }
            if (EngineMode == "Wasapi")
            {
                Logger.LogError("WASAPI output failed on all devices (engine=Wasapi, no fallback).");
                return;
            }
            int woNum = -1;
            string selName = selected.FriendlyName;
            uint devCount = WaveOutNumDevs();
            for (int i = 0; i < devCount; i++)
            {
                WaveOutCaps caps;
                if (waveOutGetDevCaps((uint)i, out caps, (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(WaveOutCaps))) != 0) continue;
                string pn = caps.szPname ?? "";
                if (pn.Length == 0) continue;
                if (selName.StartsWith(pn) || pn.StartsWith(selName.Substring(0, Math.Min(20, selName.Length)))) { woNum = i; break; }
            }
            var wo = new WaveOutEvent { DesiredLatency = 100, DeviceNumber = woNum };
            wo.Init(_mixer);
            wo.Play();
            _out = wo;
            Logger.LogWarning("Output started (WaveOut fallback, device " + woNum + " for " + selName + ").");
        }

        // ---- Built-in relay (server role) ----
        // The same plugin acts as the voice relay when it runs on a server:
        // a plain UDP forwarder on the Relay Port, authenticating packets with
        // the shared-secret token. Mirrors the original standalone relay.
        private class RelayPeer { public IPEndPoint Ep; public DateTime Last; }
        private readonly Dictionary<string, RelayPeer> _relayPeers = new Dictionary<string, RelayPeer>();
        private UdpClient _relayUdp;
        private bool _relayStarted;
        private float _relayRetryTimer;
        private bool _relayBindWarned;

        private void MaybeStartRelay()
        {
            if (_relayStarted) return;
            _relayRetryTimer += Time.deltaTime;
            if (_relayRetryTimer < 10f) return;
            _relayRetryTimer = 0f;
            try
            {
                if (ZNet.instance == null || !ZNet.instance.IsServer()) return;
            }
            catch { return; }
            try
            {
                _relayUdp = new UdpClient(RelayPortNow);
                new Thread(RelayLoop) { IsBackground = true }.Start();
                _relayStarted = true;
                Logger.LogInfo("SwiftVoiceChat relay listening on udp " + RelayPortNow);
            }
            catch (Exception ex)
            {
                // A sibling server process on the same machine may already hold the
                // port; keep retrying and take over when it stops.
                if (!_relayBindWarned) { _relayBindWarned = true; Logger.LogWarning("SwiftVoiceChat relay: udp " + RelayPortNow + " unavailable (" + ex.Message + ") - will keep retrying."); }
            }
        }

        private void RelayLoop()
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (_relayUdp != null)
            {
                byte[] data;
                try { data = _relayUdp.Receive(ref ep); } catch { break; }
                try { RelayHandle(data, ep); } catch { }
            }
        }

        private void RelayHandle(byte[] data, IPEndPoint from)
        {
            if (data.Length < 2) return;
            int t = data[0];
            int nl = data[1];
            int toff = t == 0 ? 2 + nl : 5 + nl;
            if (data.Length < toff + 16) return;
            string name;
            try { name = Encoding.UTF8.GetString(data, 2, nl); } catch { return; }
            byte[] token = RelayToken();
            for (int i = 0; i < 16; i++) if (data[toff + i] != token[i]) return;
            DateTime now = DateTime.UtcNow;
            var targets = new List<IPEndPoint>();
            lock (_relayPeers)
            {
                _relayPeers[name] = new RelayPeer { Ep = from, Last = now };
                if (t == 1)
                {
                    foreach (var kv in _relayPeers)
                        if (kv.Key != name && (now - kv.Value.Last).TotalSeconds < 30) targets.Add(kv.Value.Ep);
                }
            }
            foreach (var a in targets) { try { _relayUdp.Send(data, data.Length, a); } catch { } }
        }

        private string _relayInfo;
        private bool _noHostWarned;

        // The relay follows the game server: use the host the game client connected to
        // (ZNet.m_serverHost, set by the join flow). When the game connection has no
        // usable host string (e.g. Steam-invite joins), returns null and voice stays
        // off for the session.
        private string RelayHost()
        {
            try
            {
                var f = typeof(ZNet).GetField("m_serverHost", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                string h = f != null ? f.GetValue(null) as string : null;
                if (!string.IsNullOrEmpty(h) && h.IndexOf('.') >= 0) return h;
            }
            catch { }
            return null;
        }

        private void StartPipeline()
        {
            _myName = Player.m_localPlayer.GetPlayerName();
            RefreshDeviceLists();
            string relayHost = RelayHost();
            if (relayHost == null)
            {
                if (!_noHostWarned) { _noHostWarned = true; Logger.LogWarning("SwiftVoiceChat: no relay host (game server host unreadable) - voice chat is off for this session."); }
                return;
            }
            _udp = new UdpClient();
            _udp.Connect(relayHost, RelayPortNow);
            try { _relayInfo = relayHost + ":" + RelayPortNow + " -> " + _udp.Client.RemoteEndPoint; } catch { _relayInfo = relayHost + ":" + RelayPortNow; }
            Logger.LogInfo("SwiftVoiceChat relay endpoint: " + _relayInfo);
            _toggleOn = true;
            _running = true;
            _rxThread = new Thread(ReceiveLoop) { IsBackground = true };
            _rxThread.Start();
            _encoder = new Concentus.Structs.OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
            _encoder.Bitrate = 48000;
            _encoder.Complexity = 10;
            _encoder.UseInbandFEC = true;
            _encoder.PacketLossPercent = 5;
            _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)) { ReadFully = true };
            try { StartMic(); } catch (Exception ex) { Logger.LogError("StartMic failed: " + ex.Message); }
            try { StartOutput(); } catch (Exception ex) { Logger.LogError("StartOutput failed: " + ex.Message); }
            SendHello();
            Logger.LogInfo("SwiftVoiceChat pipeline started as " + _myName);
        }

        private void StopPipeline()
        {
            _running = false;
            try { _mic?.StopRecording(); _mic?.Dispose(); } catch { }
            _mic = null;
            try { _out?.Stop(); _out?.Dispose(); } catch { }
            _out = null;
            try { _rawOut?.Dispose(); } catch { }
            _rawOut = null;
            try { _udp?.Close(); } catch { }
            _udp = null;
            // NOTE: _serverSecret is deliberately NOT cleared here. The
            // pipeline stops and restarts on death/respawn while the game
            // session (and the secret the server handed us) is still valid,
            // and the secret is only re-distributed on join - wiping it here
            // left the restarted pipeline authenticating with the empty cfg
            // value, so the relay silently dropped every packet both ways.
            // It is cleared in Update once the game session itself ends.
            _peers.Clear();
            _buffers.Clear();
            _decoders.Clear();
            _lastSeq.Clear();
        }

        // The secret this instance authenticates relay packets with:
        // - on a server (incl. single-player / listen host): the [Relay] Secret
        //   cfg value, auto-generated on first start (see EnsureServerSecret);
        // - on a client: the secret the server handed us over the game
        //   connection; falls back to the cfg value until that arrives.
        private string EffectiveSecret()
        {
            try { if (ZNet.instance != null && ZNet.instance.IsServer()) return _secret.Value ?? ""; } catch { }
            if (!string.IsNullOrEmpty(_serverSecret)) return _serverSecret;
            return _secret.Value ?? "";
        }

        // Server side: make sure a relay secret exists. Generates a random one
        // into the cfg on first start; an admin-provided cfg value is kept.
        private void EnsureServerSecret()
        {
            if (_secretEnsured) return;
            try { if (ZNet.instance == null || !ZNet.instance.IsServer()) return; } catch { return; }
            _secretEnsured = true;
            if (!string.IsNullOrEmpty(_secret.Value)) return;
            var bytes = new byte[16];
            using (var rng = System.Security.Cryptography.RNGCryptoServiceProvider.Create()) rng.GetBytes(bytes);
            var sb = new StringBuilder();
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            _secret.Value = sb.ToString();
            Config.Save();
            Logger.LogInfo("SwiftVoiceChat: generated a new relay secret and saved it to the config. It is handed to players automatically when they join (over the game connection).");
        }

        internal string ServerSecretForDistribution()
        {
            EnsureServerSecret();
            try { if (ZNet.instance == null || !ZNet.instance.IsServer()) return null; } catch { return null; }
            return _secret.Value;
        }

        // Registers the secret-distribution RPC on the current ZRoutedRpc
        // instance, re-registering if the instance is replaced (new session).
        // Called lazily from Update: ZRoutedRpc only exists once ZNet is up,
        // which is still well before any peer finishes connecting.
        internal void RegisterSecretRpc()
        {
            try
            {
                var inst = ZRoutedRpc.instance;
                if (inst == null || ReferenceEquals(inst, _rpcBoundInstance)) return;
                inst.Register<ZPackage>(SecretRpcName, new Action<long, ZPackage>(RPC_SwiftVoiceChatSecret));
                _rpcBoundInstance = inst;
                Logger.LogInfo("SwiftVoiceChat: secret distribution RPC registered.");
            }
            catch (Exception ex) { Logger.LogWarning("SwiftVoiceChat: RPC registration failed: " + ex.Message); }
        }

        internal static void LogInfo(string msg) { var i = Instance; if (i != null) i.Logger.LogInfo(msg); }
        internal static void LogWarning(string msg) { var i = Instance; if (i != null) i.Logger.LogWarning(msg); }

        // ZNet.GetPeer(ZRpc) is private in this build; reach it by reflection
        // (its existence and signature were verified against the game assembly).
        private static readonly System.Reflection.MethodInfo GetPeerByRpcMethod =
            AccessTools.Method(typeof(ZNet), "GetPeer", new System.Type[] { typeof(ZRpc) });

        internal ZNetPeer FindPeer(ZRpc rpc)
        {
            try { return GetPeerByRpcMethod != null ? GetPeerByRpcMethod.Invoke(ZNet.instance, new object[] { rpc }) as ZNetPeer : null; }
            catch { return null; }
        }

        // Client side: the server hands us the relay secret over the game
        // connection. Only the server peer may send it (on a client, the one
        // peer flagged m_server). ZRoutedRpc.GetServerPeerID is private in
        // this build, hence the peer-flag check.
        private static void RPC_SwiftVoiceChatSecret(long sender, ZPackage pkg)
        {
            try
            {
                if (ZNet.instance == null || ZNet.instance.IsServer()) return;
                var peer = ZNet.instance.GetPeer(sender);
                if (peer == null || !peer.m_server) return;
                if (pkg == null || pkg.Size() <= 0) return;
                string s = pkg.ReadString();
                if (string.IsNullOrEmpty(s)) return;
                _serverSecret = s;
                _serverSecretDirty = true;
                if (Instance != null) Instance.Logger.LogInfo("SwiftVoiceChat: received the relay secret from the server.");
            }
            catch { }
        }

        private byte[] RelayToken()
        {
            string s = EffectiveSecret();
            if (s.Length == 0) return new byte[16];
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
                var t = new byte[16];
                Array.Copy(h, t, 16);
                return t;
            }
        }

        private void SendHello()
        {
            if (_udp == null || _myName == null) return;
            byte[] name = Encoding.UTF8.GetBytes(_myName);
            byte[] token = RelayToken();
            byte[] pkt = new byte[2 + name.Length + 16];
            pkt[0] = 0;
            pkt[1] = (byte)name.Length;
            Array.Copy(name, 0, pkt, 2, name.Length);
            Array.Copy(token, 0, pkt, 2 + name.Length, 16);
            try { _udp.Send(pkt, pkt.Length); } catch { }
        }

        private bool Transmitting(bool loud)
        {
            if (_mutedSelf) return false;
            var kb = Keyboard.current;
            if (kb == null) return false;
            if (kb[_keyAnnounce.Value].isPressed) return true;
            string mode = _txMode.Value;
            if (mode == "OpenMic") return true;
            if (mode == "Announce") return true;
            if (mode == "VoiceActivation")
            {
                if (loud) _vaHoldUntil = Time.realtimeSinceStartup + 0.3f;
                return Time.realtimeSinceStartup < _vaHoldUntil;
            }
            if (mode == "PushToTalk") return kb[_keyTalk.Value].isPressed;
            return _toggleOn || kb[_keyTalk.Value].isPressed;
        }

        private bool AnnounceHeld()
        {
            var kb = Keyboard.current;
            return kb != null && kb[_keyAnnounce.Value].isPressed;
        }

        private void OnMicData(object sender, WaveInEventArgs e)
        {
            lock (_micLock)
            {
                int samples = e.BytesRecorded / 2;
                for (int i = 0; i < samples; i++)
                {
                    _pcmShort[_pcmFill++] = BitConverter.ToInt16(e.Buffer, i * 2);
                    if (_pcmFill == 960)
                    {
                        ProcessFrame();
                        _pcmFill = 0;
                    }
                }
            }
        }

        // RNNoise (native) suppression: lazily LoadLibrary()s the rnnoise.dll
        // sitting next to this assembly and creates one DenoiseState. Any
        // failure marks _rnFailed (logged once) and the mic path silently
        // falls back to the hand-rolled suppressor / raw input.
        private bool EnsureRnNoise()
        {
            if (_rnState != IntPtr.Zero) return true;
            if (_rnFailed) return false;
            try
            {
                string dir = System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
                string path = System.IO.Path.Combine(dir, "rnnoise.dll");
                IntPtr h = LoadLibrary(path);
                if (h == IntPtr.Zero) { _rnFailed = true; Logger.LogWarning("SwiftVoiceChat: rnnoise.dll load failed: " + path); return false; }
                int fs = rnnoise_get_frame_size();
                if (fs != 480) { _rnFailed = true; Logger.LogWarning("SwiftVoiceChat: unexpected rnnoise frame size " + fs + "."); return false; }
                _rnState = rnnoise_create(IntPtr.Zero);
                if (_rnState == IntPtr.Zero) { _rnFailed = true; Logger.LogWarning("SwiftVoiceChat: rnnoise_create returned null."); return false; }
                Logger.LogInfo("SwiftVoiceChat: RNNoise ready.");
                return true;
            }
            catch (Exception ex)
            {
                _rnFailed = true;
                Logger.LogWarning("SwiftVoiceChat: RNNoise unavailable: " + ex.Message);
                return false;
            }
        }

        // Runs RNNoise over _nsBuf in place: two 480-sample frames, converting
        // between the normalized float range and RNNoise's int16-range floats.
        private void ApplyRnNoise()
        {
            for (int half = 0; half < 2; half++)
            {
                int off = half * 480;
                for (int i = 0; i < 480; i++) _rnIn[i] = _nsBuf[off + i] * 32768f;
                rnnoise_process_frame(_rnState, _rnOut, _rnIn);
                for (int i = 0; i < 480; i++) _nsBuf[off + i] = _rnOut[i] / 32768f;
            }
        }

        private void ProcessFrame()
        {
            // Sender-side light white-noise suppression (own mic, before encode):
            // tame the high-frequency hiss band, then a downward expander against
            // a slowly-tracked noise floor. The gate/level below run on the
            // suppressed signal, so steady hiss alone no longer opens the mic.
            // When RNNoise is enabled it replaces the hand-rolled suppressor:
            // the loop below then only converts to float, and RNNoise processes
            // _nsBuf afterwards (still before the gate/level computation).
            bool rnOn = _rnNoise.Value;
            bool nsOn = _micNoiseSupp.Value && !rnOn;
            for (int i = 0; i < 960; i++)
            {
                float x = _pcmShort[i] / 32768f;
                if (nsOn)
                {
                    _nsLp += 0.42f * (x - _nsLp);
                    x = _nsLp + (x - _nsLp) * 0.55f;
                    float hp = 0.985f * (_nsHpY + x - _nsHpX);
                    _nsHpX = x; _nsHpY = hp; x = hp;
                    float ae = Math.Abs(x);
                    _nsEnv += (ae - _nsEnv) * (ae > _nsEnv ? 0.02f : 0.0008f);
                    _nsFloor += (_nsEnv - _nsFloor) * (_nsEnv < _nsFloor ? 0.0005f : 0.00005f);
                    if (_nsFloor < 0.001f) _nsFloor = 0.001f; else if (_nsFloor > 0.2f) _nsFloor = 0.2f;
                    float thr = _nsFloor * 2.8f; if (thr < 0.008f) thr = 0.008f;
                    float rr = _nsEnv / thr; if (rr > 1f) rr = 1f;
                    float tgt = 0.12f + 0.88f * rr * rr;
                    _nsGain += (tgt - _nsGain) * (tgt > _nsGain ? 0.01f : 0.0015f);
                    x *= _nsGain;
                }
                _nsBuf[i] = x;
            }
            if (rnOn && !_rnFailed && EnsureRnNoise())
            {
                try { ApplyRnNoise(); }
                catch (Exception ex) { _rnFailed = true; Logger.LogWarning("SwiftVoiceChat: RNNoise failed, disabling: " + ex.Message); }
            }
            double sum = 0;
            for (int i = 0; i < 960; i++) { double v = _nsBuf[i]; sum += v * v; }
            double rms = Math.Sqrt(sum / 960);
            double db = 20 * Math.Log10(rms + 1e-9);
            bool loud = db > _gateDb.Value;
            _micDb = (float)db;
            _micHot = loud;
            if (loud) _gateHoldUntil = Time.realtimeSinceStartup + 0.3f;
            if (!Transmitting(loud)) return;
            if (!loud && Time.realtimeSinceStartup > _gateHoldUntil) return;

            if (_autoGain.Value && loud)
            {
                double target = -18.0;
                double adj = Math.Pow(10, (target - db) / 20.0);
                _autoGainMul = (float)Math.Max(0.5, Math.Min(4.0, _autoGainMul * 0.95 + adj * 0.05));
            }
            float totalGain = _micGain.Value * (_autoGain.Value ? _autoGainMul : 1f);

            short[] gained = new short[960];
            for (int i = 0; i < 960; i++)
            {
                float v = _nsBuf[i] * 32768f * totalGain;
                if (v > 32767f) v = 32767f;
                if (v < -32768f) v = -32768f;
                gained[i] = (short)v;
            }
            byte[] opus = new byte[512];
            int len;
            try { len = _encoder.Encode(gained, 960, opus, 512); }
            catch { return; }
            if (len <= 0) return;

            _txSeq++;
            if (_loopback.Value)
            {
                byte[] exact = new byte[len];
                Array.Copy(opus, exact, len);
                DecodeAndQueue(_myName, exact, _txSeq);
            }

            if (_udp == null) return;
            byte[] name = Encoding.UTF8.GetBytes(_myName);
            byte[] token = RelayToken();
            byte[] pkt = new byte[2 + name.Length + 2 + 1 + 16 + len];
            pkt[0] = 1;
            pkt[1] = (byte)name.Length;
            Array.Copy(name, 0, pkt, 2, name.Length);
            pkt[2 + name.Length] = (byte)(_txSeq >> 8);
            pkt[3 + name.Length] = (byte)(_txSeq & 0xFF);
            pkt[4 + name.Length] = (byte)((_txMode.Value == "Announce" || AnnounceHeld()) ? 1 : 0);
            Array.Copy(token, 0, pkt, 5 + name.Length, 16);
            Array.Copy(opus, 0, pkt, 21 + name.Length, len);
            try { _udp.Send(pkt, pkt.Length); } catch { }
        }

        private void DecodeAndQueue(string name, byte[] opus, int seq)
        {
            var decoder = _decoders.GetOrAdd(name, n => new Concentus.Structs.OpusDecoder(48000, 1));
            var buffer = _buffers.GetOrAdd(name, n => new RingBuffer());
            var stats = _lossStats.GetOrAdd(name, n => new int[2]);
            if (_lastSeq.TryGetValue(name, out var last))
            {
                int gap = (seq - last - 1) & 0xFFFF;
                if (gap > 0 && gap <= 5)
                {
                    stats[0] += gap;
                    stats[1] += gap;
                    for (int g = 0; g < gap; g++) DecodeOne(decoder, buffer, new byte[0]);
                }
            }
            _lastSeq[name] = seq;
            stats[1] += 1;
            DecodeOne(decoder, buffer, opus);
        }

        private void DecodeOne(IOpusDecoder decoder, RingBuffer buffer, byte[] opus)
        {
            short[] pcm = new short[960];
            int decoded;
            try { decoded = decoder.Decode(opus, pcm, 960, false); }
            catch { return; }
            double sum = 0;
            for (int i = 0; i < decoded; i++) { _pcmFloat[i] = pcm[i] / 32768f; sum += _pcmFloat[i] * _pcmFloat[i]; }
            if (decoded > 0 && Math.Sqrt(sum / decoded) > 0.02)
            {
                // speaking level marker is set by caller via buffer name lookup in Update; cheap approach below
            }
            buffer.Write(_pcmFloat, decoded);
        }

        private void ReceiveLoop()
        {
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (_running)
            {
                byte[] data;
                try { data = _udp.Receive(ref any); }
                catch { break; }
                if (data.Length < 2) continue;
                if (data[0] != 1) continue;
                int nl = data[1];
                if (data.Length < 21 + nl) continue;
                string name = Encoding.UTF8.GetString(data, 2, nl);
                if (name == _myName) continue;
                int seq = (data[2 + nl] << 8) | data[3 + nl];
                bool announce = data[4 + nl] != 0;
                byte[] opus = new byte[data.Length - 21 - nl];
                Array.Copy(data, 21 + nl, opus, 0, opus.Length);
                _lastHeard[name] = Time.realtimeSinceStartup;
                if (announce) _announceUntil[name] = Time.realtimeSinceStartup + 0.6f;
                DecodeAndQueue(name, opus, seq);
            }
        }

        private void Update()
        {
            // The secret the server handed us is valid for the whole game
            // session: it survives pipeline restarts (death/respawn), and
            // is dropped only when the game connection itself is gone
            // (disconnected / back at the menu, i.e. ZNet destroyed). A new
            // session's server distributes its own secret on join anyway.
            if (ZNet.instance == null && _serverSecret != null)
            {
                _serverSecret = null;
                _serverSecretDirty = false;
            }
            EnsureServerSecret();
            MaybeStartRelay();
            RegisterSecretRpc();
            if (_serverSecretDirty)
            {
                _serverSecretDirty = false;
                if (_running) SendHello();
            }
            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb[_keyPanel.Value].wasPressedThisFrame)
                {
                    SetPanelOpen(!_panelOpen);
                }
                if (kb[_keyToggle.Value].wasPressedThisFrame) _toggleOn = !_toggleOn;
                if (kb[_keyMute.Value].wasPressedThisFrame) _mutedSelf = !_mutedSelf;
                if (_toggleOn != _prevToggle || _mutedSelf != _prevMuted)
                {
                    if (_mutedSelf != _prevMuted) ShowNotice(_mutedSelf ? "Mute on" : "Mute off", _mutedSelf ? new Color(1f, 0.45f, 0.45f) : new Color(0.55f, 1f, 0.55f));
                    else ShowNotice(_toggleOn ? "Microphone enabled" : "Microphone disabled", _toggleOn ? new Color(0.55f, 1f, 0.55f) : new Color(0.8f, 0.8f, 0.8f));
                    _prevToggle = _toggleOn; _prevMuted = _mutedSelf;
                }
            }

            if (!InWorld())
            {
                if (_running) StopPipeline();
                return;
            }
            if (!_running) { StartPipeline(); return; }

            _helloTimer += Time.deltaTime;
            if (_helloTimer > 5f) { _helloTimer = 0f; SendHello(); }

            _statsTimer += Time.deltaTime;
            if (_statsTimer > 4f)
            {
                _statsTimer = 0f;
                foreach (var kv in _lossStats)
                {
                    if (_peers.TryGetValue(kv.Key, out var prov) && kv.Value[1] > 20)
                    {
                        float loss = (float)kv.Value[0] / kv.Value[1];
                        if (loss > 0.02f) prov.JitterTarget = Math.Min(6240, prov.JitterTarget + 960);
                        else if (kv.Value[0] == 0) prov.JitterTarget = Math.Max(2400, prov.JitterTarget - 480);
                    }
                    kv.Value[0] = 0;
                    kv.Value[1] = 0;
                }
            }

            _peerTimer += Time.deltaTime;
            if (_peerTimer < 0.1f) return;
            _peerTimer = 0f;

            var me = Player.m_localPlayer;
            Vector3 myPos = me.transform.position;
            Vector3 head = myPos + Vector3.up * 1.6f;
            Vector3 fwd = me.transform.forward;
            fwd.y = 0;
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward; else fwd.Normalize();
            bool underwater = false;
            if (_underwaterMuffle.Value)
            {
                try { underwater = me.IsSwimming(); } catch { }
            }
            bool indoors = false;
            try { indoors = me.InShelter(); } catch { }

            foreach (var kv in _buffers)
            {
                string name = kv.Key;
                if (!_peers.TryGetValue(name, out var provider))
                {
                    provider = new PeerVoiceProvider { Buffer = kv.Value };
                    _peers[name] = provider;
                    _mixer.AddMixerInput(provider);
                }
                Vector3 peerPos = myPos;
                bool found = false;
                foreach (var p in Player.GetAllPlayers())
                {
                    if (p.GetPlayerName() == name) { peerPos = p.transform.position; found = true; break; }
                }
                bool announcing = _announceUntil.TryGetValue(name, out var aUntil) && Time.realtimeSinceStartup < aUntil;
                if (announcing)
                {
                    float ag = _muted.Contains(name) ? 0f : 1f;
                    if (_volumes.TryGetValue(name, out var apv)) ag *= apv;
                    ag *= _masterVolume.Value;
                    provider.Gain = ag;
                    provider.Pan = 0f;
                    provider.Occluded = false;
                    provider.MuffleAll = false;
                    provider.ReverbWet = 0.25f;
                    continue;
                }
                if (!found && name != _myName) { provider.Gain = 0f; continue; }
                Vector3 peerHead = peerPos + Vector3.up * 1.6f;
                Vector3 to = peerPos - myPos;
                float dist = to.magnitude;
                float gain;
                if (dist <= _fullRange.Value) gain = 1f;
                else if (dist >= _hearRange.Value) gain = 0f;
                else gain = 1f - (dist - _fullRange.Value) / (_hearRange.Value - _fullRange.Value);
                bool occluded = false;
                if (_occlusion.Value && dist > 1f)
                {
                    Vector3 dirv = peerHead - head;
                    if (Physics.Raycast(head, dirv.normalized, out var hit, dirv.magnitude - 1.5f))
                        occluded = true;
                }
                if (occluded) gain *= _occludedVolume.Value;
                if (_muted.Contains(name)) gain = 0f;
                if (_volumes.TryGetValue(name, out var pv)) gain *= pv;
                gain *= _masterVolume.Value;
                provider.Gain = gain;
                provider.Occluded = occluded;
                provider.MuffleAll = underwater;
                provider.ReverbWet = (_reverbEnabled.Value && indoors) ? _reverbMix.Value : 0f;
                Vector3 dir = dist > 0.01f ? to / dist : Vector3.zero;
                // Pan sign: cross(fwd, dir).y — positive when the speaker is
                // to the right. (Was negated until 1.0.9, which mirrored
                // left/right; fixed in 1.0.10.)
                float cross = fwd.z * dir.x - fwd.x * dir.z;
                provider.Pan = Mathf.Clamp(cross, -1f, 1f);
            }
        }

        private void OnGUI()
        {
            if (_showIndicators.Value && _running)
            {
                float y = _listY.Value;
                var me = Player.m_localPlayer;
                var drawnNames = new HashSet<string>();
                // My own row is pinned to the TOP of the list, above the
                // speaker rows. It stays up, always at full brightness,
                // while I am audibly transmitting, and fades out once I
                // stop. Under the name sits the mic level meter - the
                // same meter as in the F8 panel.
                if (!string.IsNullOrEmpty(_myName))
                {
                    float nowRt = Time.realtimeSinceStartup;
                    if (_micHot && Transmitting(_micHot)) _selfTxAt = nowRt;
                    float selfAge = nowRt - _selfTxAt;
                    if (selfAge < 1.0f)
                    {
                        float fade = selfAge <= 0.35f ? 1f : 1f - (selfAge - 0.35f) / 0.65f;
                        if (!DrawAvatar(_myName, _listX.Value, y, new Color(1f, 1f, 1f, fade)))
                            DrawSpeaker(_listX.Value + 11f, y + 13f, fade);
                        GUI.color = Color.white;
                        var hst = new GUIStyle(GUI.skin.label) { fontSize = 19 };
                        hst.normal.textColor = new Color(1f, 1f, 1f, fade);
                        GUI.Label(new Rect(_listX.Value + 26f, y, 300, 28), _myName, hst);
                        DrawMicLevelBar(_listX.Value + 26f, y + 22f, Mathf.Clamp01((_micDb + 60f) / 60f), _micHot, fade);
                        drawnNames.Add(_myName);
                        y += 26f;
                    }
                }
                foreach (var kv in _lastHeard)
                {
                    if (kv.Key == _myName) continue;
                    float heardAge = Time.realtimeSinceStartup - kv.Value;
                    if (heardAge < 1.2f)
                    {
                        // Slow fade-out instead of blinking off at 0.35s.
                        float fade = heardAge <= 0.35f ? 1f : 1f - (heardAge - 0.35f) / 0.85f;
                        float alpha = 0.35f;
                        float dist = -1f;
                        if (me != null)
                        {
                            foreach (var p in Player.GetAllPlayers())
                            {
                                if (p.GetPlayerName() == kv.Key)
                                {
                                    float d = Vector3.Distance(me.transform.position, p.transform.position);
                                    dist = d;
                                    alpha = d <= 10f ? 1f : d >= 80f ? 0.35f : 1f - 0.65f * (d - 10f) / 70f;
                                    break;
                                }
                            }
                        }
                        string dstr = dist >= 0f ? " (" + Mathf.RoundToInt(dist) + "m)" : "";
                        drawnNames.Add(kv.Key);
                        float lvl = 0f;
                        if (_peers.TryGetValue(kv.Key, out var lpv)) lvl = lpv.Level;
                        float pulse = (0.45f + 0.55f * Mathf.Clamp01(lvl * 1.6f)) * fade;
                        bool ann = _announceUntil.TryGetValue(kv.Key, out var au) && Time.realtimeSinceStartup < au;
                        // Voice gauge (the 1.0.5 distance bar, repurposed
                        // in 1.0.0): the fill is the peer's live heard
                        // level - the same post-gain Level that drives the
                        // brightness pulse above, mapped with the same *1.6
                        // scale - and the distance value (1 - dist /
                        // HearingRange) is its ceiling, drawn as a tick on
                        // the track. The fill moves up and down with the
                        // voice between empty (silence) and that ceiling,
                        // so a distant speaker's gauge peaks lower than a
                        // close one's. Announce ignores distance, so its
                        // ceiling is full; an unknown distance is full as
                        // well.
                        float barFrac = 1f;
                        if (!ann && dist >= 0f && _hearRange.Value > 0f)
                            barFrac = Mathf.Clamp01(1f - dist / _hearRange.Value);
                        float gaugeFrac = Mathf.Min(Mathf.Clamp01(lvl * 1.6f), barFrac);
                        if (ann)
                        {
                            bool annAv = DrawAvatar(kv.Key, _listX.Value, y, new Color(1f, 1f, 1f, alpha * pulse));
                            float ax = annAv ? _listX.Value + 26f : _listX.Value;
                            var ast = new GUIStyle(GUI.skin.label) { fontSize = 21, fontStyle = FontStyle.Bold };
                            ast.normal.textColor = new Color(1f, 0.45f, 0.3f, alpha * pulse);
                            GUI.Label(new Rect(ax, y, 340, 28), "ANNOUNCE: " + kv.Key + dstr, ast);
                            DrawSpeakerGauge(ax + 2f, y + 22f, gaugeFrac, barFrac);
                        }
                        else
                        {
                            if (!DrawAvatar(kv.Key, _listX.Value, y, new Color(1f, 1f, 1f, alpha * pulse)))
                                DrawSpeaker(_listX.Value + 11f, y + 13f, pulse);
                            GUI.color = Color.white;
                            var nst = new GUIStyle(GUI.skin.label) { fontSize = 19 };
                            nst.normal.textColor = new Color(1f, 1f, 1f, alpha * pulse);
                            GUI.Label(new Rect(_listX.Value + 26f, y, 300, 28), kv.Key + dstr, nst);
                            DrawSpeakerGauge(_listX.Value + 26f, y + 22f, gaugeFrac, barFrac);
                        }
                        y += 26f;
                    }
                }
            }
            if (_noticeText != null && Time.realtimeSinceStartup < _noticeUntil)
            {
                var cs = new GUIStyle(GUI.skin.label) { fontSize = 38, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                var gf = GameFont();
                if (gf != null) cs.font = gf;
                cs.normal.textColor = Color.yellow;
                float nw = 460f, nh = 72f;
                float nx = Screen.width / 2f - nw / 2f, ny = Screen.height / 2f - 110f;
                GUI.Label(new Rect(nx, ny, nw, nh), _noticeText, cs);
            }
            if (_running && !_mutedSelf && (AnnounceHeld() || _txMode.Value == "Announce"))
            {
                var as2 = new GUIStyle(GUI.skin.label) { fontSize = 28, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                var gf2 = GameFont();
                if (gf2 != null) as2.font = gf2;
                as2.normal.textColor = new Color(1f, 0.45f, 0.3f);
                GUI.Label(new Rect(Screen.width / 2f - 230f, 14f, 460f, 48f), "ANNOUNCE", as2);
            }
            if (_running)
            {
                Color micCol; bool micSlash = false;
                if (_mutedSelf) { micCol = new Color(1f, 0.35f, 0.35f); micSlash = true; }
                else if (MicLiveForDisplay()) micCol = new Color(0.45f, 1f, 0.45f);
                else micCol = new Color(0.75f, 0.75f, 0.75f, 0.8f);
                DrawMicIcon(30f, Screen.height - 36f, micCol, micSlash);
            }
            if (_running && _showIndicators.Value)
            {
                float ay = 66f;
                foreach (var kv in _announceUntil)
                {
                    if (kv.Key == _myName) continue;
                    if (Time.realtimeSinceStartup < kv.Value && _lastHeard.TryGetValue(kv.Key, out var lh) && Time.realtimeSinceStartup - lh < 0.35f)
                    {
                        var bs = new GUIStyle(GUI.skin.label) { fontSize = 28, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                        var gf3 = GameFont();
                        if (gf3 != null) bs.font = gf3;
                        bs.normal.textColor = new Color(1f, 0.45f, 0.3f);
                        GUI.Label(new Rect(Screen.width / 2f - 230f, ay, 460f, 48f), "ANNOUNCE: " + kv.Key, bs);
                        ay += 44f;
                    }
                }
            }
            // speaking indicator above players' heads (speaker icon drawn from rects)
            if (_showIndicators.Value && _running && Camera.main != null)
            {
                foreach (var p in Player.GetAllPlayers())
                {
                    string pn = p.GetPlayerName();
                    bool speaking;
                    float iconFade = 1f;
                    if (pn == _myName) speaking = _micHot && Transmitting(_micHot);
                    else if (_lastHeard.TryGetValue(pn, out float lt))
                    {
                        float age = Time.realtimeSinceStartup - lt;
                        speaking = age < 1.2f;
                        if (age > 0.35f) iconFade = 1f - (age - 0.35f) / 0.85f;
                    }
                    else speaking = false;
                    if (!speaking) continue;
                    var cam = Camera.main;
                    Vector3 sp = cam.WorldToScreenPoint(p.transform.position + Vector3.up * 2.15f);
                    if (sp.z < 0) continue;
                    float gx = sp.x / cam.pixelWidth * Screen.width;
                    float gy = Screen.height - sp.y / cam.pixelHeight * Screen.height;
                    DrawSpeaker(gx + _iconOffX.Value, gy + _iconOffY.Value, iconFade);
                }
                GUI.color = Color.white;
            }
            // Position preview: while the settings panel is open, draw sample
            // hearing-list rows at the list's real position so its placement
            // against the HUD can be checked without anyone speaking.
            if (_panelOpen && _showIndicators.Value)
            {
                var ev = Event.current;
                var handle = new Rect(_listX.Value, _listY.Value, 280f, 80f);
                if (ev.type == EventType.MouseDown && handle.Contains(ev.mousePosition))
                {
                    _dragList = true;
                    _dragOff = ev.mousePosition - new Vector2(_listX.Value, _listY.Value);
                }
                if (_dragList && ev.type == EventType.MouseDrag)
                {
                    _listX.Value = Mathf.Clamp(ev.mousePosition.x - _dragOff.x, 0f, Screen.width - 120f);
                    _listY.Value = Mathf.Clamp(ev.mousePosition.y - _dragOff.y, 0f, Screen.height - 40f);
                }
                if (_dragList && ev.type == EventType.MouseUp)
                {
                    _dragList = false;
                    Config.Save();
                }
                float py = _listY.Value;
                // Own-row sample first: the live list pins my row to the
                // top, with the mic level meter under the name (drawn
                // here with a static representative value).
                DrawAvatarPlaceholder(_listX.Value, py, new Color(1f, 1f, 1f, 0.9f));
                GUI.color = Color.white;
                var ost = new GUIStyle(GUI.skin.label) { fontSize = 19 };
                ost.normal.textColor = new Color(1f, 1f, 1f, 0.9f);
                GUI.Label(new Rect(_listX.Value + 26f, py, 300, 28), "Sample (you)", ost);
                DrawMicLevelBar(_listX.Value + 26f, py + 22f, 0.65f, true, 0.9f);
                py += 26f;
                // Speaker-row samples: avatar placeholder frame on the
                // left, name, and the voice gauge under the name - a
                // static representative voice level capped by the
                // sample's distance ceiling, as in the live rows.
                float[] sampleDist = { 12f, 45f };
                float[] sampleLvl = { 0.7f, 0.3f };
                for (int i = 0; i < sampleDist.Length; i++)
                {
                    DrawAvatarPlaceholder(_listX.Value, py, new Color(1f, 1f, 1f, 0.6f));
                    GUI.color = Color.white;
                    var pst = new GUIStyle(GUI.skin.label) { fontSize = 19 };
                    pst.normal.textColor = new Color(1f, 1f, 1f, 0.6f);
                    GUI.Label(new Rect(_listX.Value + 26f, py, 300, 28), "Sample (" + Mathf.RoundToInt(sampleDist[i]) + "m)", pst);
                    float sfrac = _hearRange.Value > 0f ? Mathf.Clamp01(1f - sampleDist[i] / _hearRange.Value) : 1f;
                    DrawSpeakerGauge(_listX.Value + 26f, py + 22f, Mathf.Min(sampleLvl[i], sfrac), sfrac);
                    py += 26f;
                }
            }
            // Overhead icon preview: while the panel is open, draw the speaking
            // icon over the local player's head (or a fallback spot) on an opaque
            // pad; dragging the pad adjusts the icon offset.
            if (_panelOpen && _showIndicators.Value && _running && Camera.main != null && Player.m_localPlayer != null)
            {
                var cam2 = Camera.main;
                Vector3 hp = cam2.WorldToScreenPoint(Player.m_localPlayer.transform.position + Vector3.up * 2.15f);
                float ax, ay2;
                if (hp.z > 0) { ax = hp.x / cam2.pixelWidth * Screen.width; ay2 = Screen.height - hp.y / cam2.pixelHeight * Screen.height; }
                else { ax = Screen.width / 2f; ay2 = Screen.height * 0.3f; }
                float cxp = ax + _iconOffX.Value;
                float cyp = ay2 + _iconOffY.Value;
                var pad = new Rect(cxp - 42f, cyp - 42f, 84f, 84f);
                var ev2 = Event.current;
                if (ev2.type == EventType.MouseDown && pad.Contains(ev2.mousePosition) && !_panelRect.Contains(ev2.mousePosition))
                {
                    _dragIcon = true;
                    _dragIconStart = ev2.mousePosition;
                    _dragIconBase = new Vector2(_iconOffX.Value, _iconOffY.Value);
                }
                if (_dragIcon && ev2.type == EventType.MouseDrag)
                {
                    _iconOffX.Value = Mathf.Clamp(_dragIconBase.x + (ev2.mousePosition.x - _dragIconStart.x), -400f, 400f);
                    _iconOffY.Value = Mathf.Clamp(_dragIconBase.y + (ev2.mousePosition.y - _dragIconStart.y), -400f, 400f);
                }
                if (_dragIcon && ev2.type == EventType.MouseUp)
                {
                    _dragIcon = false;
                    Config.Save();
                }
                GUI.color = new Color(0f, 0f, 0f, 0.55f);
                GUI.DrawTexture(pad, _whiteTex);
                DrawSpeaker(cxp, cyp);
                GUI.color = Color.white;
                var ist = new GUIStyle(GUI.skin.label) { fontSize = 13 };
                ist.normal.textColor = new Color(1f, 1f, 1f, 0.85f);
                GUI.Label(new Rect(cxp - 60f, cyp + 44f, 120f, 20f), "Speaking icon", ist);
            }
            if (!_panelOpen) return;
            _panelRect.width = 620f;
            float maxH = Screen.height - 30f; if (maxH < 400f) maxH = 400f;
            _panelRect.height = Mathf.Min(maxH, (_micDropOpen || _outDropOpen) ? 940f : 840f);
            if (_panelRect.y + _panelRect.height > Screen.height) _panelRect.y = Mathf.Max(0f, Screen.height - _panelRect.height);
            var prevSkin = GUI.skin;
            var prevColor = GUI.color;
            var prevBg = GUI.backgroundColor;
            var prevContent = GUI.contentColor;
            var prevDepth = GUI.depth;
            GUI.skin = PanelSkin();
            GUI.color = Color.white;
            GUI.backgroundColor = Color.white;
            GUI.contentColor = Color.white;
            GUI.depth = -1000;
            _panelRect = GUI.Window(918273, _panelRect, DrawPanel, "SwiftVoiceChat Settings (" + _keyPanel.Value + ")", PanelStyle());
            GUI.skin = prevSkin;
            GUI.color = prevColor;
            GUI.backgroundColor = prevBg;
            GUI.contentColor = prevContent;
            GUI.depth = prevDepth;
        }

        private readonly Dictionary<string, Texture2D> _avatars = new Dictionary<string, Texture2D>(); // player name -> Steam avatar texture (client only)
        private readonly Dictionary<string, float> _avatarRetryAt = new Dictionary<string, float>(); // player name -> next avatar fetch attempt time

        // Steam avatar for a player name, resolved through the ZNet player
        // list (CrossNetworkUserInfo carries the platform user ID) and
        // SteamFriends. Returns null until Steam has the image (avatars
        // load asynchronously; retried at most once a second per name) and
        // for non-Steam (crossplay) players - callers fall back to the
        // speaker icon. Textures are cached per player name.
        private Texture2D GetAvatarTexture(string playerName)
        {
            if (string.IsNullOrEmpty(playerName)) return null;
            if (_avatars.TryGetValue(playerName, out var cached)) return cached;
            float now = Time.realtimeSinceStartup;
            if (_avatarRetryAt.TryGetValue(playerName, out var nextTry) && now < nextTry) return null;
            _avatarRetryAt[playerName] = now + 1f;
            try
            {
                if (ZNet.instance == null) return null;
                ulong sid = 0;
                foreach (var pi in ZNet.instance.GetPlayerList())
                {
                    if (pi.m_name == playerName)
                    {
                        ulong.TryParse(pi.m_userInfo.m_id.m_userID, out sid);
                        break;
                    }
                }
                // Individual-account SteamID64 range. Crossplay IDs
                // (PlayFab and friends) are not numeric Steam IDs, so
                // they stop here and keep the fallback icon.
                if (sid <= 76561197960265728UL || sid >= 76561210000000000UL) return null;
                int img = Steamworks.SteamFriends.GetMediumFriendAvatar(new Steamworks.CSteamID(sid));
                if (img <= 0) return null;
                if (!Steamworks.SteamUtils.GetImageSize(img, out uint w, out uint h) || w == 0 || h == 0 || w > 256 || h > 256) return null;
                var data = new byte[(int)(w * h * 4)];
                if (!Steamworks.SteamUtils.GetImageRGBA(img, data, data.Length)) return null;
                // Steam hands the image out vertically flipped; flip the
                // rows so the avatar is upright in Unity texture space.
                var tex = new Texture2D((int)w, (int)h, TextureFormat.RGBA32, false);
                var flipped = new byte[data.Length];
                int rowBytes = (int)w * 4;
                for (int yy = 0; yy < (int)h; yy++)
                    Array.Copy(data, yy * rowBytes, flipped, ((int)h - 1 - yy) * rowBytes, rowBytes);
                tex.LoadRawTextureData(flipped);
                tex.Apply();
                _avatars[playerName] = tex;
                return tex;
            }
            catch
            {
                return null;
            }
        }

        // Draws the player's Steam avatar in a list row's left icon slot
        // (22x22, left of the name). Returns false when no avatar is
        // available yet, so the caller can fall back to the speaker icon.
        private bool DrawAvatar(string playerName, float x, float y, Color tint)
        {
            var tex = GetAvatarTexture(playerName);
            if (tex == null) return false;
            var prev = GUI.color;
            GUI.color = tint;
            GUI.DrawTexture(new Rect(x + 1f, y + 2f, 22f, 22f), tex);
            GUI.color = prev;
            return true;
        }

        // Placeholder avatar frame for the settings panel's sample rows:
        // the same 22x22 left slot as a real Steam avatar, drawn as an
        // outline box (sample rows have no real player to take one from).
        private void DrawAvatarPlaceholder(float x, float y, Color tint)
        {
            var prev = GUI.color;
            GUI.color = tint;
            GUI.DrawTexture(new Rect(x + 1f, y + 2f, 22f, 22f), Texture2D.whiteTexture);
            GUI.color = new Color(0f, 0f, 0f, tint.a * 0.85f);
            GUI.DrawTexture(new Rect(x + 2f, y + 3f, 20f, 20f), Texture2D.whiteTexture);
            GUI.color = prev;
        }

        // Voice gauge drawn under a speaker row's name (the 1.0.5
        // distance bar's track, repurposed in 1.0.0): a dim track with
        // a green fill of width fill (0..1) that moves with the speaker's
        // heard level, plus a pale tick at ceiling (0..1) - the distance
        // value the fill can never pass. Constant colors - no fade; the
        // fill follows the voice, the tick follows distance only.
        private void DrawSpeakerGauge(float x, float y, float fill, float ceiling)
        {
            const float w = 110f, h = 4f;
            var prev = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, 0.18f);
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
            GUI.color = new Color(0.35f, 0.85f, 0.4f, 0.9f);
            GUI.DrawTexture(new Rect(x, y, w * Mathf.Clamp01(fill), h), Texture2D.whiteTexture);
            GUI.color = new Color(1f, 1f, 1f, 0.55f);
            GUI.DrawTexture(new Rect(x + w * Mathf.Clamp01(ceiling) - 1f, y, 2f, h), Texture2D.whiteTexture);
            GUI.color = prev;
        }

        // Mic level meter in the F8 panel's style, sized for a list row:
        // black track, green fill while the mic is hot (gray fill when
        // not), and the yellow noise-gate marker - the same value
        // mapping as the panel meter (dB -60..0 -> 0..1). Drawn under
        // my own name in the speaker list; distinct from the distance
        // bar above (pale track, plain green fill, no gate marker).
        private void DrawMicLevelBar(float x, float y, float frac, bool hot, float alpha)
        {
            const float w = 110f, h = 4f;
            var prev = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.55f * alpha);
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
            GUI.color = hot ? new Color(0.3f, 0.95f, 0.3f, 0.9f * alpha) : new Color(0.45f, 0.45f, 0.45f, 0.9f * alpha);
            GUI.DrawTexture(new Rect(x + 1, y + 1, (w - 2) * Mathf.Clamp01(frac), h - 2), Texture2D.whiteTexture);
            float gfrac = Mathf.Clamp01((_gateDb.Value + 60f) / 60f);
            GUI.color = new Color(1f, 0.85f, 0.2f, 0.95f * alpha);
            GUI.DrawTexture(new Rect(x + (w - 2) * gfrac, y, 2, h), Texture2D.whiteTexture);
            GUI.color = prev;
        }

        private void DrawSpeaker(float cx, float cy, float bright = 1f)
        {
            GUI.color = new Color(0.35f, 1f, 0.35f, 0.95f * bright);
            float x = cx - 11;
            float y = cy - 8;
            GUI.DrawTexture(new Rect(x, y + 5, 4, 6), _whiteTex);
            GUI.DrawTexture(new Rect(x + 4, y + 5, 2, 6), _whiteTex);
            GUI.DrawTexture(new Rect(x + 6, y + 3, 2, 10), _whiteTex);
            GUI.DrawTexture(new Rect(x + 8, y + 1, 2, 14), _whiteTex);
            GUI.color = new Color(0.35f, 1f, 0.35f, 0.75f * bright);
            GUI.DrawTexture(new Rect(x + 13, y + 4, 2, 8), _whiteTex);
            GUI.DrawTexture(new Rect(x + 17, y + 2, 2, 12), _whiteTex);
        }

        private void DrawMicIcon(float cx, float cy, Color col, bool slashed)
        {
            var prev = GUI.color;
            GUI.color = col;
            GUI.DrawTexture(new Rect(cx - 4, cy - 13, 8, 15), _whiteTex);
            GUI.DrawTexture(new Rect(cx - 9, cy - 5, 3, 9), _whiteTex);
            GUI.DrawTexture(new Rect(cx + 6, cy - 5, 3, 9), _whiteTex);
            GUI.DrawTexture(new Rect(cx - 9, cy + 3, 18, 3), _whiteTex);
            GUI.DrawTexture(new Rect(cx - 1, cy + 6, 3, 6), _whiteTex);
            GUI.DrawTexture(new Rect(cx - 6, cy + 12, 13, 3), _whiteTex);
            if (slashed)
            {
                var m = GUI.matrix;
                GUIUtility.RotateAroundPivot(-45f, new Vector2(cx, cy));
                GUI.DrawTexture(new Rect(cx - 13, cy - 2, 26, 4), _whiteTex);
                GUI.matrix = m;
            }
            GUI.color = prev;
        }

        private bool MicLiveForDisplay()
        {
            if (AnnounceHeld() || _txMode.Value == "Announce") return false;
            var kb = Keyboard.current;
            switch (_txMode.Value)
            {
                case "OpenMic": return true;
                case "VoiceActivation": return Time.realtimeSinceStartup < _vaHoldUntil;
                case "PushToTalk": return kb != null && kb[_keyTalk.Value].isPressed;
                default: return _toggleOn || (kb != null && kb[_keyTalk.Value].isPressed);
            }
        }

        private void ShowNotice(string text, Color col)
        {
            _noticeText = text;
            _noticeColor = col;
            _noticeUntil = Time.realtimeSinceStartup + 2.0f;
        }

        private Font GameFont()
        {
            if (_gameFont != null) return _gameFont;
            foreach (var f in Resources.FindObjectsOfTypeAll<Font>())
                if (f.name.IndexOf("Norse", StringComparison.OrdinalIgnoreCase) >= 0) { _gameFont = f; break; }
            if (_gameFont == null)
                foreach (var f in Resources.FindObjectsOfTypeAll<Font>())
                    if (f.name.IndexOf("Averia", StringComparison.OrdinalIgnoreCase) >= 0) { _gameFont = f; break; }
            return _gameFont;
        }

        private void DrawPanel(int id)
        {
            _panelScroll = GUILayout.BeginScrollView(_panelScroll);
            GUILayout.Label("[Keys]");
            GUILayout.Label(_keyTalk.Value + ": hold to talk (PushToTalk mode)");
            GUILayout.Label(_keyToggle.Value + ": toggle microphone on/off");
            GUILayout.Label(_keyMute.Value + ": mute");
            GUILayout.Label(_keyPanel.Value + ": open/close this settings panel");
            GUILayout.Label(_keyAnnounce.Value + ": hold to announce (everyone hears you while held)");
            GUILayout.Label("Keys can be changed in the [Keys] section of the config (or a config manager).");
            GUILayout.Label("In Announce transmit mode, everyone hears you regardless of distance.");
            GUILayout.Space(8);
            GUILayout.Label("Relay: " + (_relayInfo ?? "not connected"));
            GUILayout.Label("Transmit mode: " + _txMode.Value);
            if (GUILayout.Button("Cycle transmit mode"))
            {
                string[] modes = { "PushToTalk", "Toggle", "VoiceActivation", "OpenMic", "Announce" };
                int i = Array.IndexOf(modes, _txMode.Value);
                _txMode.Value = modes[(i + 1) % modes.Length];
                Config.Save();
            }
            GUILayout.Space(6);
            GUILayout.Label("[Receive volume] Master: " + _masterVolume.Value.ToString("0.0"));
            float nmv = GUILayout.HorizontalSlider(_masterVolume.Value, 0f, 2f);
            if (Math.Abs(nmv - _masterVolume.Value) > 0.01f) { _masterVolume.Value = nmv; Config.Save(); }
            GUILayout.Label("Players (per-player volume / mute)");
            _peerScroll = GUILayout.BeginScrollView(_peerScroll, GUILayout.Height(190));
            foreach (var kv in _buffers)
            {
                string name = kv.Key;
                if (name == _myName) continue;
                float v = _volumes.TryGetValue(name, out var cur) ? cur : 1f;
                GUILayout.Label(name + "  vol " + v.ToString("0.0") + (_muted.Contains(name) ? "  [MUTED]" : ""));
                float nv = GUILayout.HorizontalSlider(v, 0f, 2f);
                if (Math.Abs(nv - v) > 0.01f) { _volumes[name] = nv; SavePlayerConfig(); }
                if (GUILayout.Button(_muted.Contains(name) ? "Unmute " + name : "Mute " + name))
                {
                    if (_muted.Contains(name)) _muted.Remove(name); else _muted.Add(name);
                    SavePlayerConfig();
                }
            }
            GUILayout.EndScrollView();
            GUILayout.Space(6);
            GUILayout.Label("Output engine: " + (EngineMode == "Wasapi" ? (_rawOut != null ? "WASAPI" : "WaveOut") : "WaveOut"));
            GUILayout.Space(6);
            if (GUILayout.Button("Refresh device lists")) RefreshDeviceLists(true);
            GUILayout.Label("Microphone (current: " + (_micIndex.Value < 0 ? "default" : _micIndex.Value + ": " + (_micIndex.Value < _micNames.Length ? _micNames[_micIndex.Value] : "?")) + ")");
            if (GUILayout.Button(_micDropOpen ? "Close mic list" : "Select microphone")) _micDropOpen = !_micDropOpen;
            if (_micDropOpen)
            {
                _micScroll = GUILayout.BeginScrollView(_micScroll, GUILayout.Height(120));
                if (GUILayout.Button("(-1) System default")) { _micIndex.Value = -1; Config.Save(); if (_running) StartMic(); _micDropOpen = false; }
                for (int i = 0; i < _micNames.Length; i++)
                {
                    int idx = i;
                    if (GUILayout.Button("(" + idx + ") " + _micNames[idx])) { _micIndex.Value = idx; Config.Save(); if (_running) StartMic(); _micDropOpen = false; }
                }
                GUILayout.EndScrollView();
            }
            GUILayout.Space(6);
            GUILayout.Label("Output (current: " + (_outIndex.Value < 0 ? "default" : _outIndex.Value + ": " + (_outIndex.Value < _outNames.Length ? _outNames[_outIndex.Value] : "?")) + ")");
            if (GUILayout.Button(_outDropOpen ? "Close output list" : "Select output")) _outDropOpen = !_outDropOpen;
            if (_outDropOpen)
            {
                _outScroll = GUILayout.BeginScrollView(_outScroll, GUILayout.Height(120));
                if (GUILayout.Button("(-1) System default")) { _outIndex.Value = -1; Config.Save(); if (_running) StartOutput(); _outDropOpen = false; }
                for (int i = 0; i < _outNames.Length; i++)
                {
                    int idx = i;
                    if (GUILayout.Button("(" + idx + ") " + _outNames[idx])) { _outIndex.Value = idx; Config.Save(); if (_running) StartOutput(); _outDropOpen = false; }
                }
                GUILayout.EndScrollView();
            }
            GUILayout.Space(6);
            GUILayout.Label("Mic level: " + (_micHot ? "sound detected" : "---"));
            Rect mr = GUILayoutUtility.GetRect(260, 14);
            float mfrac = Mathf.Clamp01((_micDb + 60f) / 60f);
            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.DrawTexture(mr, _whiteTex);
            GUI.color = _micHot ? new Color(0.3f, 0.95f, 0.3f, 0.9f) : new Color(0.45f, 0.45f, 0.45f, 0.9f);
            GUI.DrawTexture(new Rect(mr.x + 1, mr.y + 1, (mr.width - 2) * mfrac, mr.height - 2), _whiteTex);
            float gfrac = Mathf.Clamp01((_gateDb.Value + 60f) / 60f);
            GUI.color = new Color(1f, 0.85f, 0.2f, 0.95f);
            GUI.DrawTexture(new Rect(mr.x + (mr.width - 2) * gfrac, mr.y, 2, mr.height), _whiteTex);
            GUI.color = Color.white;
            GUILayout.Space(4);
            GUILayout.Label("Mic gain: " + _micGain.Value.ToString("0.0"));
            _micGain.Value = GUILayout.HorizontalSlider(_micGain.Value, 0f, 3f);
            GUILayout.Label("Noise gate (dB): " + _gateDb.Value.ToString("0"));
            _gateDb.Value = GUILayout.HorizontalSlider(_gateDb.Value, -70f, -20f);
            _autoGain.Value = GUILayout.Toggle(_autoGain.Value, "Auto gain");
            bool nsBefore = _micNoiseSupp.Value;
            _micNoiseSupp.Value = GUILayout.Toggle(_micNoiseSupp.Value, "Noise suppression (white-noise reduction on your microphone)");
            if (_micNoiseSupp.Value != nsBefore) Config.Save();
            bool rnBefore = _rnNoise.Value;
            _rnNoise.Value = GUILayout.Toggle(_rnNoise.Value, "RNNoise (AI noise suppression on your microphone)");
            if (_rnNoise.Value != rnBefore) Config.Save();
            bool monoBefore = _monoMode.Value;
            _monoMode.Value = GUILayout.Toggle(_monoMode.Value, "Mono mode (no left/right panning on received voices)");
            if (_monoMode.Value != monoBefore) { MonoModeFlag = _monoMode.Value; Config.Save(); }
            _loopback.Value = GUILayout.Toggle(_loopback.Value, "Loopback test");
            GUILayout.Space(4);
            GUILayout.EndScrollView();
            if (GUILayout.Button("Close (" + _keyPanel.Value + ")")) SetPanelOpen(false);
            GUI.DragWindow();
        }
    }

    // While the settings panel is open, the game's own cursor drivers
    // must not run: GameCamera.UpdateMouseCapture (called every frame
    // from GameCamera.LateUpdate) re-locks and re-hides the mouse for
    // gameplay, and Menu.UpdateCursor / FejdStartup.UpdateCursor drive
    // the cursor for their scenes. This prefix suppresses them while
    // the panel is open and applies the freed cursor in their place -
    // the same override BepInEx ConfigurationManager uses
    // (NativeCursor_WindowOverride), which works in this game.
    [HarmonyPatch]
    internal static class PatchPanelCursorOverride
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new[]
            {
                AccessTools.Method(typeof(GameCamera), "UpdateMouseCapture"),
                AccessTools.Method(typeof(Menu), "UpdateCursor"),
                AccessTools.Method(typeof(FejdStartup), "UpdateCursor"),
            };
            foreach (var t in targets)
                if (t != null) yield return t;
        }

        private static bool Prefix()
        {
            if (Plugin.PanelOpenFlag && Application.isFocused)
            {
                var p = Plugin.Instance;
                if (p != null) p.ApplyPanelCursor();
                return false;
            }
            return true;
        }
    }

    // While the settings panel is open, mouse clicks on it must not swing
    // weapons: with the cursor freed and no game menu open, nothing else
    // blocks Attack/Block input.
    [HarmonyPatch(typeof(ZInput), "GetButton")]
    internal static class PatchPanelGetButton
    {
        private static void Postfix(string name, ref bool __result)
        {
            if (__result && Plugin.PanelOpenFlag
                && (name == "Attack" || name == "Block" || name == "SecondaryAttack"))
                __result = false;
        }
    }

    [HarmonyPatch(typeof(ZInput), "GetButtonDown")]
    internal static class PatchPanelGetButtonDown
    {
        private static void Postfix(string name, ref bool __result)
        {
            if (__result && Plugin.PanelOpenFlag
                && (name == "Attack" || name == "Block" || name == "SecondaryAttack"))
                __result = false;
        }
    }

    // While the settings panel is open, mouse movement must not rotate the
    // camera: the cursor is freed for the panel, so without this the view
    // would keep steering while the user drags sliders.
    [HarmonyPatch(typeof(ZInput), "GetMouseDelta")]
    internal static class PatchPanelGetMouseDelta
    {
        private static void Postfix(ref Vector2 __result)
        {
            if (Plugin.PanelOpenFlag) __result = Vector2.zero;
        }
    }

    // While the settings panel is open, the mouse wheel must not zoom
    // the camera: every game-side wheel consumer (GameCamera.UpdateCamera
    // and UpdateFreeFly for zoom, Player.UpdatePlacement for build-piece
    // rotation, Minimap.UpdateMap for map zoom) reads the wheel through
    // ZInput.GetMouseScrollWheel, so zeroing its result while the panel
    // is open stops all of them for exactly the panel-open period and
    // restores them the moment the panel closes. The panel's own scroll
    // views are IMGUI (Event.current), which does not go through ZInput,
    // so they keep scrolling normally.
    [HarmonyPatch(typeof(ZInput), "GetMouseScrollWheel")]
    internal static class PatchPanelGetMouseScrollWheel
    {
        private static void Postfix(ref float __result)
        {
            if (Plugin.PanelOpenFlag) __result = 0f;
        }
    }

    // Server side: when a player's connection handshake completes
    // (ZNet.RPC_PeerInfo is one of the last steps of a join), hand that
    // peer the relay secret over the game connection. Only players who
    // actually joined receive it, so the relay token stays unknown to
    // anyone who never got into the game.
    [HarmonyPatch(typeof(ZNet), "RPC_PeerInfo")]
    internal static class PatchPeerInfoSecret
    {
        private static void Postfix(ZNet __instance, ZRpc rpc)
        {
            try
            {
                if (__instance == null || !__instance.IsServer()) return;
                var p = Plugin.Instance;
                if (p == null) return;
                string secret = p.ServerSecretForDistribution();
                if (string.IsNullOrEmpty(secret)) return;
                var peer = p.FindPeer(rpc);
                if (peer == null) return;
                p.RegisterSecretRpc();
                if (ZRoutedRpc.instance == null) return;
                var pkg = new ZPackage();
                pkg.Write(secret);
                ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, Plugin.SecretRpcName, new object[] { pkg });
                Plugin.LogInfo("SwiftVoiceChat: sent the relay secret to " + (string.IsNullOrEmpty(peer.m_playerName) ? "peer " + peer.m_uid : peer.m_playerName) + " over the game connection.");
            }
            catch (Exception ex)
            {
                Plugin.LogWarning("SwiftVoiceChat: secret distribution failed: " + ex.Message);
            }
        }
    }
}
