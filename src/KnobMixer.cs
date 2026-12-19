// Knob Mixer
// Atur volume aplikasi Windows (kayak Volume Mixer) pakai knob M-VAVE SMC-PAD atau controller MIDI lain.
// Ditulis buat .NET Framework 4.x (C# 5) biar bisa di-compile pakai csc.exe bawaan Windows, tanpa download apa-apa.
//
// Compile: jalanin build.cmd (compile doang) atau pasang.cmd (compile + pasang) di folder project.
//   Detail perintahnya ada di build.ps1. Hasilnya build\Soundboard.exe, butuh file di lib\ + soundboard.html di sebelahnya.
//   (Windows.winmd cuma dibutuhin pas compile, buat MIDI Bluetooth. Pas jalan, API-nya udah ada di Windows 10/11.)
// Cek tanpa buka jendela (nulis laporan ke file, gak ngubah volume):
//   Soundboard.exe --selftest laporan.txt

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KnobMixer
{
    // ======================= MIDI (winmm.dll) =======================
    static class WinMM
    {
        public delegate void MidiInProc(IntPtr hMidiIn, int wMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MIDIINCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
            public uint dwSupport;
        }

        [DllImport("winmm.dll")] public static extern int midiInGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "midiInGetDevCapsW")]
        public static extern int midiInGetDevCaps(UIntPtr uDeviceID, ref MIDIINCAPS caps, int cbMidiInCaps);
        [DllImport("winmm.dll")] public static extern int midiInOpen(out IntPtr lphMidiIn, int uDeviceID, MidiInProc dwCallback, IntPtr dwInstance, int dwFlags);
        [DllImport("winmm.dll")] public static extern int midiInStart(IntPtr hMidiIn);
        [DllImport("winmm.dll")] public static extern int midiInStop(IntPtr hMidiIn);
        [DllImport("winmm.dll")] public static extern int midiInReset(IntPtr hMidiIn);
        [DllImport("winmm.dll")] public static extern int midiInClose(IntPtr hMidiIn);

        public const int CALLBACK_FUNCTION = 0x30000;
        public const int MIM_CLOSE = 0x3C2;
        public const int MIM_DATA = 0x3C3;
        public const int MMSYSERR_ALLOCATED = 4;
    }

    class MidiInput : IDisposable
    {
        public readonly int Id;
        public readonly string Name;
        public int Error = -1;
        public volatile bool Closed;   // udah (atau lagi) ditutup sama kita: pesan yang masih nyangkut diabaikan
        public Action<MidiInput, int> OnData;
        public static Action<MidiInput> OnLost;   // jalurnya mati sendiri (bukan kita yang nutup)
        IntPtr handle = IntPtr.Zero;
        int key;

        // Satu callback buat semua input, disimpen static biar gak pernah dibuang garbage collector,
        // walau winmm masih sempet manggil sesaat setelah jalurnya ditutup. Input dicari lewat nomor (dwInstance).
        static readonly WinMM.MidiInProc Proc = StaticCallback;
        static readonly Dictionary<int, MidiInput> Live = new Dictionary<int, MidiInput>();
        static int nextKey;

        public MidiInput(int id, string name) { Id = id; Name = name; }

        public bool Open()
        {
            lock (Live) { key = ++nextKey; Live[key] = this; }
            Error = WinMM.midiInOpen(out handle, Id, Proc, new IntPtr(key), WinMM.CALLBACK_FUNCTION);
            if (Error == 0)
            {
                Error = WinMM.midiInStart(handle);
                if (Error == 0) return true;
                WinMM.midiInClose(handle);
            }
            handle = IntPtr.Zero;
            lock (Live) Live.Remove(key);
            return false;
        }

        // Jalan di thread milik winmm. Cuma diterusin, kerjaan beneran di thread UI.
        static void StaticCallback(IntPtr h, int msg, IntPtr inst, IntPtr p1, IntPtr p2)
        {
            MidiInput m;
            lock (Live) { if (!Live.TryGetValue((int)inst.ToInt64(), out m)) return; }
            if (m.Closed) return;
            if (msg == WinMM.MIM_CLOSE)
            {
                // Bukan kita yang nutup: alatnya ilang / layanan MIDI Windows restart.
                var lost = OnLost;
                if (lost != null) lost(m);
                return;
            }
            if (msg != WinMM.MIM_DATA) return;
            int packed = (int)(p1.ToInt64() & 0xFFFFFF);
            // Knob Mixer butuh CC (knob & tombol) dan note (pad, dioper ke soundboard).
            // Clock, aftertouch, dll gak usah ngebangunin thread UI.
            int kind = packed & 0xF0;
            if (kind != 0xB0 && kind != 0x80 && kind != 0x90) return;
            var cb = m.OnData;
            if (cb != null) cb(m, packed);
        }

        public void Dispose()
        {
            Closed = true;
            lock (Live) Live.Remove(key);
            IntPtr h = handle;
            if (h == IntPtr.Zero) return;
            handle = IntPtr.Zero;
            WinMM.midiInStop(h);
            WinMM.midiInReset(h);
            WinMM.midiInClose(h);
        }

        public static List<MidiInput> List()
        {
            var list = new List<MidiInput>();
            int n = WinMM.midiInGetNumDevs();
            for (int i = 0; i < n; i++)
            {
                var caps = new WinMM.MIDIINCAPS();
                if (WinMM.midiInGetDevCaps(new UIntPtr((uint)i), ref caps, Marshal.SizeOf(typeof(WinMM.MIDIINCAPS))) == 0)
                    list.Add(new MidiInput(i, caps.szPname));
            }
            return list;
        }
    }

    // ======================= Windows Core Audio (COM) =======================
    enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCo { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(EDataFlow dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        void GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out int pcDevices);
        void Item(int nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl(IntPtr AudioSessionGuid, int StreamFlags, out IntPtr SessionControl);
        void GetSimpleAudioVolume(IntPtr AudioSessionGuid, int StreamFlags, out IntPtr AudioVolume);
        void GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int SessionCount);
        void GetSession(int SessionCount, out IAudioSessionControl2 Session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        // IAudioSessionControl
        void GetState(out int pRetVal);
        void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        void GetGroupingParam(out Guid pRetVal);
        void SetGroupingParam(ref Guid Override, ref Guid EventContext);
        void RegisterAudioSessionNotification(IntPtr NewNotifications);
        void UnregisterAudioSessionNotification(IntPtr NewNotifications);
        // IAudioSessionControl2
        void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        void GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();   // 0 = suara sistem, 1 = bukan
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        void SetMasterVolume(float fLevel, ref Guid EventContext);
        void GetMasterVolume(out float pfLevel);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr pNotify);
        void UnregisterControlChangeNotify(IntPtr pNotify);
        void GetChannelCount(out uint pnChannelCount);
        void SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        void SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        void GetMasterVolumeLevel(out float pfLevelDB);
        void GetMasterVolumeLevelScalar(out float pfLevel);
    }

    class AudioSession
    {
        public string Key;     // nama proses huruf kecil, misal "chrome". "#system" = suara sistem.
        public string Label;   // nama yang enak dibaca, misal "Google Chrome"
        public uint Pid;
        public ISimpleAudioVolume Vol;
    }

    // Daftar proses + induknya, buat nyari aplikasi asli di balik proses pembantu kayak WebView2.
    static class ProcTree
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr hObject);

        public static void Snapshot(Dictionary<uint, uint> parent, Dictionary<uint, string> name)
        {
            IntPtr snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return;
            try
            {
                var e = new PROCESSENTRY32W();
                e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (!Process32FirstW(snap, ref e)) return;
                do
                {
                    parent[e.th32ProcessID] = e.th32ParentProcessID;
                    string exe = e.szExeFile ?? "";
                    if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe = exe.Substring(0, exe.Length - 4);
                    name[e.th32ProcessID] = exe;   // huruf aslinya disimpen buat label; pembandingan pakai huruf kecil
                } while (Process32NextW(snap, ref e));
            }
            finally { CloseHandle(snap); }
        }
    }

    static class AudioApi
    {
        const int CLSCTX_ALL = 23;
        const int DEVICE_STATE_ACTIVE = 1;
        const int AudioSessionStateExpired = 2;
        public static Guid EventCtx = new Guid("6c3f7a2e-1b7d-4c55-9a4e-5b8a2f0d9c11");
        static readonly Dictionary<string, string> descCache = new Dictionary<string, string>();
        // Proses pembantu yang suaranya sebenernya milik aplikasi induknya (misal WhatsApp pakai WebView2).
        static readonly HashSet<string> Helpers = new HashSet<string> { "msedgewebview2" };
        // Proses bawaan Windows yang cuma "ngejalanin" aplikasi lain. Kalau ketemunya ini, induknya gak berguna.
        static readonly HashSet<string> ShellHosts = new HashSet<string>
            { "explorer", "svchost", "sihost", "runtimebroker", "applicationframehost", "services", "wininit", "winlogon" };

        // Kalau yang bunyi proses pembantu, naik ke induknya sampai ketemu aplikasi aslinya.
        static uint HostPid(uint pid, Dictionary<uint, uint> parent, Dictionary<uint, string> name)
        {
            uint cur = pid;
            for (int depth = 0; depth < 6; depth++)
            {
                string nm;
                if (!name.TryGetValue(cur, out nm)) return pid;
                nm = nm.ToLowerInvariant();
                if (!Helpers.Contains(nm)) return ShellHosts.Contains(nm) ? pid : cur;
                uint up;
                if (!parent.TryGetValue(cur, out up) || up == 0 || up == cur || !name.ContainsKey(up)) return pid;
                cur = up;
            }
            return pid;
        }

        // Lepas objek COM begitu gak dipakai, biar gak numpuk nunggu garbage collector.
        // Sengaja ReleaseComObject (bukan FinalRelease): objek sesi yang sama bisa ada di daftar lama & baru.
        public static void Rel(object o)
        {
            try { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch { }
        }

        // Semua sesi suara di semua output yang aktif (speaker, headset, CABLE, dll).
        public static List<AudioSession> GetSessions()
        {
            var result = new List<AudioSession>();
            var parent = new Dictionary<uint, uint>();
            var pname = new Dictionary<uint, string>();
            try { ProcTree.Snapshot(parent, pname); } catch { }
            IMMDeviceEnumerator en = null;
            IMMDeviceCollection devs = null;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                en.EnumAudioEndpoints(EDataFlow.eRender, DEVICE_STATE_ACTIVE, out devs);
                int n;
                devs.GetCount(out n);
                for (int d = 0; d < n; d++)
                {
                    IMMDevice dev = null;
                    object o = null;
                    IAudioSessionEnumerator se = null;
                    try
                    {
                        devs.Item(d, out dev);
                        Guid iid = typeof(IAudioSessionManager2).GUID;
                        dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o);
                        ((IAudioSessionManager2)o).GetSessionEnumerator(out se);
                        int c;
                        se.GetCount(out c);
                        for (int i = 0; i < c; i++)
                        {
                            IAudioSessionControl2 s = null;
                            bool keep = false;
                            try
                            {
                                se.GetSession(i, out s);
                                int state;
                                s.GetState(out state);
                                if (state == AudioSessionStateExpired) continue;
                                uint pid;
                                s.GetProcessId(out pid);
                                var sess = new AudioSession { Pid = pid, Vol = (ISimpleAudioVolume)s };
                                if (s.IsSystemSoundsSession() == 0) { sess.Key = "#system"; sess.Label = "Suara sistem Windows"; }
                                else
                                {
                                    string key, label;
                                    if (!ProcInfo(HostPid(pid, parent, pname), pname, out key, out label)) continue;
                                    sess.Key = key;
                                    sess.Label = label;
                                }
                                result.Add(sess);
                                keep = true;
                            }
                            catch { }
                            finally { if (!keep) Rel(s); }
                        }
                    }
                    catch { }
                    finally { Rel(se); Rel(o); Rel(dev); }
                }
            }
            finally { Rel(devs); Rel(en); }
            return result;
        }

        // Nama proses diambil dari daftar proses yang udah dibaca (murah). Keterangan resminya
        // ("Google Chrome") cuma dibaca sekali per nama aplikasi.
        static bool ProcInfo(uint pid, Dictionary<uint, string> pname, out string key, out string label)
        {
            key = null;
            label = null;
            string name;
            if (pid == 0 || !pname.TryGetValue(pid, out name) || name == "") return false;
            key = name.ToLowerInvariant();
            string desc;
            if (!descCache.TryGetValue(key, out desc))
            {
                desc = name;
                try
                {
                    using (var p = Process.GetProcessById((int)pid))
                    {
                        string fd = p.MainModule.FileVersionInfo.FileDescription;
                        if (!string.IsNullOrWhiteSpace(fd)) desc = fd.Trim();
                    }
                }
                catch { }
                // Kalau keterangannya cuma nama proses, rapihin: "WhatsApp.Root" -> "WhatsApp".
                if (string.Equals(desc, name, StringComparison.OrdinalIgnoreCase) && name.IndexOf('.') > 0)
                    desc = name.Substring(0, name.IndexOf('.'));
                descCache[key] = desc;
            }
            label = desc;
            return true;
        }

        // Volume utama Windows = output default yang lagi dipakai.
        public static IAudioEndpointVolume GetMasterEndpoint()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out dev);
                object o;
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o);
                return (IAudioEndpointVolume)o;
            }
            finally { Rel(dev); Rel(en); }
        }
    }

    // ======================= Setelan =======================
    // Tombol di alat (●, ‖, ▶, ∨, ∧). Ngirim CC 127 pas ditekan, 0 pas dilepas.
    class MediaButton
    {
        public int Cc = -1, Ch = -1;
        public string Action = "";   // "", "playpause", "stop", "next", "prev", "sbstop"
        public bool Down;            // lagi ditekan: fungsi cuma jalan pas baru ditekan, bukan selama ditahan
        public static readonly string[] Actions = { "", "playpause", "stop", "next", "prev", "sbstop" };
        public static string Label(string a)
        {
            switch (a)
            {
                case "playpause": return "Play / Pause";
                case "stop": return "Stop";
                case "next": return "Lagu berikutnya";
                case "prev": return "Lagu sebelumnya";
                case "sbstop": return "Stop semua suara soundboard";
                default: return "Gak dipakai";
            }
        }
    }

    class Knob
    {
        public int Cc = -1, Ch = -1;
        public string Target = "";   // "" = gak dipakai, "#master", "#system", atau nama proses
        public string Label = "";
        public bool Relative;        // knob muter terus (endless) yang ngirim +/- , bukan posisi 0–127
        public bool Locked;          // mode dipilih manual, jangan dideteksi otomatis lagi
        public long GraceUntil;      // abis dipasang: sinyal sebentar cuma dipakai buat deteksi, gak ngubah volume
        public int Enc;              // knob endless: 0 = belum ketahuan, 1 = 1..63 naik / 65..127 turun, 2 = 64±n
        readonly int[] hist = new int[3];
        int histN;

        // Knob biasa ngirim angka yang selalu beda tiap gerak. Kalau 3x berturut-turut angkanya sama persis
        // (misal 1,1,1), itu knob endless. Balikin true kalau barusan ketahuan.
        // 0 dan 127 gak dihitung: knob biasa yang mentok di ujung bisa ngirim angka itu berulang.
        public bool Feed(int v)
        {
            hist[0] = hist[1]; hist[1] = hist[2]; hist[2] = v;
            if (histN < 3) histN++;
            if (Locked || Relative || histN < 3 || v == 0 || v == 127) return false;
            if (hist[0] == v && hist[1] == v) { Relative = true; return true; }
            return false;
        }
        public void ResetDetect() { histN = 0; Enc = 0; }

        // Langkah knob endless: +naik / -turun, dibatasi biar volume gak loncat jauh.
        public int RelStep(int raw)
        {
            if ((raw >= 1 && raw <= 7) || raw >= 121) Enc = 1;
            else if (raw >= 57 && raw <= 71 && raw != 64) Enc = 2;
            int d = Enc == 2 ? raw - 64 : Enc == 1 ? (raw < 64 ? raw : raw - 128) : 0;
            return Math.Max(-12, Math.Min(12, d));
        }
    }

    // Setelan disimpen di config.txt sebelah Soundboard.exe (ikut pindah kalau exe-nya dipindah).
    // Kalau folder itu gak bisa ditulis, cadangannya di %APPDATA%\KnobMixer\config.txt.
    static class Store
    {
        public static string LastError;   // null = penyimpanan terakhir berhasil
        public static string SavedTo;
        public static string Token;       // kunci buat soundboard yang udah diizinin nyambung

        public static string[] Candidates()
        {
            var list = new List<string> { Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.txt") };
            string ad = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(ad)) list.Add(Path.Combine(Path.Combine(ad, "KnobMixer"), "config.txt"));
            return list.ToArray();
        }

        public static bool LoadFailed;    // config.txt ada tapi gak kebaca: jangan ditimpa setelan kosong

        public static void Load(Knob[] knobs, MediaButton[] buttons)
        {
            // Kalau ada dua file setelan (sebelah exe & AppData), pakai yang paling baru disimpen.
            string file = null;
            try { file = Candidates().Where(File.Exists).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault(); } catch { }
            if (file == null) return;
            // Pas baru login, file-nya kadang lagi dikunci sebentar (antivirus, OneDrive, disk lambat): coba beberapa kali.
            string[] lines = null;
            for (int attempt = 0; attempt < 5 && lines == null; attempt++)
            {
                try { lines = File.ReadAllLines(file, Encoding.UTF8); }
                catch { if (attempt < 4) Thread.Sleep(400); }
            }
            if (lines == null)
            {
                LoadFailed = true;
                LastError = "config.txt gak kebaca (mungkin lagi dikunci program lain). Perubahan gak disimpen dulu biar setelan lama gak ketimpa. Tutup & buka lagi Knob Mixer.";
                return;
            }
            try
            {
                foreach (var line in lines)
                {
                    if (line.StartsWith("token=")) { Token = line.Substring(6).Trim(); continue; }
                    if (line.StartsWith("btn"))
                    {
                        int beq = line.IndexOf('='), bn, bcc, bch;
                        if (beq < 4 || !int.TryParse(line.Substring(3, beq - 3), out bn) || bn < 1 || bn > buttons.Length) continue;
                        var bp = line.Substring(beq + 1).Split('|');
                        if (bp.Length < 3) continue;
                        buttons[bn - 1].Cc = int.TryParse(bp[0], out bcc) ? bcc : -1;
                        buttons[bn - 1].Ch = int.TryParse(bp[1], out bch) ? bch : -1;
                        buttons[bn - 1].Action = MediaButton.Actions.Contains(bp[2]) ? bp[2] : "";
                        continue;
                    }
                    if (!line.StartsWith("knob")) continue;
                    int eq = line.IndexOf('=');
                    int n;
                    if (eq < 5 || !int.TryParse(line.Substring(4, eq - 4), out n) || n < 1 || n > knobs.Length) continue;
                    var p = line.Substring(eq + 1).Split('|');
                    if (p.Length < 5) continue;
                    var k = knobs[n - 1];
                    int cc, ch;
                    k.Cc = int.TryParse(p[0], out cc) ? cc : -1;
                    k.Ch = int.TryParse(p[1], out ch) ? ch : -1;
                    k.Relative = p[2].StartsWith("rel");
                    k.Locked = p[2].EndsWith("!");
                    k.Target = p[3];
                    k.Label = p[4];
                }
            }
            catch { }
        }

        public static bool Save(Knob[] knobs, MediaButton[] buttons)
        {
            if (LoadFailed) return false;   // LastError udah ngejelasin kenapa
            var sb = new StringBuilder("# Knob Mixer. Format: knobN=cc|channel|abs/rel(! = dipilih manual)|target|nama\r\n");
            for (int i = 0; i < knobs.Length; i++)
            {
                var k = knobs[i];
                sb.Append("knob" + (i + 1) + "=" + k.Cc + "|" + k.Ch + "|" + (k.Relative ? "rel" : "abs") + (k.Locked ? "!" : "")
                          + "|" + Clean(k.Target) + "|" + Clean(k.Label) + "\r\n");
            }
            for (int i = 0; i < buttons.Length; i++)
                sb.Append("btn" + (i + 1) + "=" + buttons[i].Cc + "|" + buttons[i].Ch + "|" + buttons[i].Action + "\r\n");
            if (!string.IsNullOrEmpty(Token)) sb.Append("token=" + Token + "\r\n");
            var errors = new List<string>();
            foreach (var file in Candidates())
            {
                // Tulis ke file sementara dulu, baru ganti file aslinya. Kalau listrik mati di tengah jalan,
                // file setelan yang lama masih utuh.
                string tmp = file + ".tmp";
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                    if (File.Exists(file))
                    {
                        try { File.Replace(tmp, file, null, true); }
                        catch { File.Copy(tmp, file, true); File.Delete(tmp); }
                    }
                    else File.Move(tmp, file);
                    LastError = null;
                    SavedTo = file;
                    return true;
                }
                catch (Exception ex)
                {
                    errors.Add(ex.Message);
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
            LastError = string.Join(" / ", errors.ToArray());
            return false;
        }

        static string Clean(string s) { return (s ?? "").Replace("|", "/").Replace("\r", " ").Replace("\n", " "); }
    }

    // ======================= Tampilan =======================
    static class Gfx
    {
        public static GraphicsPath Round(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
        public static string Pct(float v) { return (int)Math.Round(v * 100) + "%"; }
    }

    class LevelBar : Control
    {
        float level = -1;
        public float Level
        {
            get { return level; }
            set { if (Math.Abs(level - value) > 0.0005f) { level = value; Invalidate(); } }
        }
        public LevelBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int h = Math.Max(4, Height / 3);
            var r = new Rectangle(0, (Height - h) / 2, Width - 1, h);
            using (var b = new SolidBrush(Color.FromArgb(47, 47, 59)))
            using (var p = Gfx.Round(r, h / 2)) g.FillPath(b, p);
            if (level < 0) return;
            int fw = (int)Math.Round((Width - 1) * Math.Min(1f, level));
            using (var b = new SolidBrush(MainForm.Accent))
            {
                if (fw >= h) { using (var p = Gfx.Round(new Rectangle(r.X, r.Y, fw, h), h / 2)) g.FillPath(b, p); }
                else if (fw > 0) g.FillEllipse(b, r.X, r.Y, h, h);
            }
        }
    }

    class Badge : Control
    {
        public Badge()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float w = Math.Max(1.5f, Width / 15f);
            using (var pen = new Pen(MainForm.Accent, w)) g.DrawEllipse(pen, w, w, Width - 2 * w - 1, Height - 2 * w - 1);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    }

    // Kotak kecil di bawah layar pas knob diputer, kayak tampilan volume Windows. Gak nyolong fokus.
    class Osd : Form
    {
        string title = "", note;
        float val = -1;
        readonly float sc;
        readonly System.Windows.Forms.Timer hideTimer;

        public Osd(float scale)
        {
            sc = scale;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(24, 24, 32);
            ForeColor = Color.White;
            DoubleBuffered = true;
            Size = new Size((int)(360 * sc), (int)(78 * sc));
            using (var p = Gfx.Round(new Rectangle(0, 0, Width, Height), (int)(14 * sc))) Region = new Region(p);
            hideTimer = new System.Windows.Forms.Timer();
            hideTimer.Tick += delegate { hideTimer.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 /* NOACTIVATE */ | 0x00000080 /* TOOLWINDOW */ | 0x00000008 /* TOPMOST */;
                return cp;
            }
        }

        public void ShowValue(string t, float v) { title = t; val = v; note = null; Pop(1300); }
        public void ShowInfo(string t, string n) { title = t; val = -1; note = n; Pop(2600); }

        void Pop(int ms)
        {
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Bottom - Height - (int)(48 * sc));
            if (!Visible) Show();
            Invalidate();
            hideTimer.Stop();
            hideTimer.Interval = ms;
            hideTimer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Color.FromArgb(72, 72, 92)))
            using (var p = Gfx.Round(new Rectangle(0, 0, Width - 1, Height - 1), (int)(14 * sc))) g.DrawPath(pen, p);
            int pad = (int)(16 * sc);
            var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            using (var f = new Font("Segoe UI", 9.5f))
                TextRenderer.DrawText(g, title, f, new Rectangle(pad, (int)(12 * sc), Width - pad * 2 - (int)(70 * sc), (int)(22 * sc)),
                    Color.FromArgb(175, 175, 190), flags);
            if (val >= 0)
            {
                using (var f = new Font("Segoe UI", 15f, FontStyle.Bold))
                    TextRenderer.DrawText(g, Gfx.Pct(val), f, new Rectangle(Width - pad - (int)(80 * sc), (int)(6 * sc), (int)(80 * sc), (int)(32 * sc)),
                        Color.White, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                int h = (int)(8 * sc), y = (int)(48 * sc), w = Width - pad * 2;
                using (var b = new SolidBrush(Color.FromArgb(47, 47, 59)))
                using (var p = Gfx.Round(new Rectangle(pad, y, w, h), h / 2)) g.FillPath(b, p);
                int fw = (int)Math.Round(w * val);
                if (fw >= h)
                    using (var b = new SolidBrush(MainForm.Accent))
                    using (var p = Gfx.Round(new Rectangle(pad, y, fw, h), h / 2)) g.FillPath(b, p);
            }
            else if (note != null)
            {
                using (var f = new Font("Segoe UI", 10f))
                    TextRenderer.DrawText(g, note, f, new Rectangle(pad, (int)(34 * sc), Width - pad * 2, (int)(40 * sc)),
                        Color.White, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }
    }

    // Nyala otomatis pas login Windows: daftar "Run" di registry akun ini (gak butuh admin).
    // Bisa juga dimatiin dari Settings > Apps > Startup.
    // Tombol "Update aplikasi". pasang.cmd (build.ps1 -Install) nyatet di sebelah exe: folder project-nya (sumber.txt)
    // & kapan kode yang kepasang terakhir diubah (versi.txt). Update = jalanin build.ps1 -Install dari folder itu:
    // compile, nutup Soundboard baik-baik, pasang, buka lagi. Jadi gak perlu buka Explorer.
    static class Updater
    {
        static string Here(string name) { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name); }

        public static string Root()
        {
            try
            {
                string f = Here("sumber.txt");
                if (!File.Exists(f)) return null;
                string root = File.ReadAllText(f).Trim();
                return root.Length > 0 && File.Exists(Path.Combine(root, "build.ps1")) ? root : null;
            }
            catch { return null; }
        }

        // Waktu terakhir isi src\ & lib\ diubah. Cara ngitungnya harus sama persis kayak di build.ps1.
        public static long SourceStamp(string root)
        {
            long max = 0;
            foreach (var sub in new[] { "src", "lib" })
            {
                string d = Path.Combine(root, sub);
                if (!Directory.Exists(d)) continue;
                foreach (var f in Directory.GetFiles(d)) max = Math.Max(max, File.GetLastWriteTimeUtc(f).Ticks);
            }
            return max;
        }

        public static long InstalledStamp()
        {
            try
            {
                long v;
                return long.TryParse(File.ReadAllText(Here("versi.txt")).Trim(), out v) ? v : 0;
            }
            catch { return 0; }
        }

        // Pemasangnya jalan di jendela PowerShell kecil (kelihatan prosesnya). Kalau gagal, jendelanya nunggu Enter
        // biar pesan error-nya kebaca. Kalau gagalnya pas compile, Soundboard yang lama tetap jalan.
        public static void Start(string root)
        {
            string ps = Path.Combine(root, "build.ps1").Replace("'", "''");
            string script = "$Host.UI.RawUI.WindowTitle = 'Update Soundboard'; " +
                "try { & '" + ps + "' -Install; Start-Sleep -Seconds 2 } " +
                "catch { Write-Host ''; Write-Host ('Update gagal: ' + $_) -ForegroundColor Red; Read-Host 'Tekan Enter buat nutup' }";
            string enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + enc)
            {
                UseShellExecute = false,
                WorkingDirectory = root
            });
        }

        // ---------- updates from GitHub (for people who installed from the repo's ZIP) ----------
        // A source folder that is a git checkout (has .git) is a dev folder: it updates from that folder as above
        // and never checks GitHub. Any other install checks the VERSION file on GitHub and can download + install.
        // The repo moved from officialfathurrizkias/ to mefathurizkiii/ (Dec 2026). GitHub still redirects the old
        // address, but that redirect can disappear, so the app uses the new one.
        public const string GitHubRepo = "mefathurizkiii/smc-pad-soundboard";
        const string VersionUrl = "https://raw.githubusercontent.com/" + GitHubRepo + "/main/VERSION";
        const string ZipUrl = "https://github.com/" + GitHubRepo + "/archive/refs/heads/main.zip";

        public static bool IsDevFolder(string root)
        {
            try { return root != null && Directory.Exists(Path.Combine(root, ".git")); } catch { return false; }
        }

        public static bool ValidVersion(string v)
        {
            return v != null && System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d{1,4}(\.\d{1,4}){1,3}$");
        }

        // VERSION next to the exe (copied there by build.ps1). Read once: it only changes with a reinstall,
        // and a reinstall restarts the app.
        static string installedVersion;
        public static string InstalledVersion()
        {
            if (installedVersion == null)
            {
                string v = "";
                try { v = File.ReadAllText(Here("VERSION")).Trim(); } catch { }
                installedVersion = ValidVersion(v) ? v : "";
            }
            return installedVersion;
        }

        // True if remote is a newer version than local (an unknown local version counts as older).
        public static bool Newer(string remote, string local)
        {
            if (!ValidVersion(remote)) return false;
            if (!ValidVersion(local)) return true;
            return new Version(remote) > new Version(local);
        }

        // Latest version number on GitHub. Runs on a pool thread; throws on network errors.
        public static Task<string> LatestVersionAsync() { return LatestVersionAsync(VersionUrl); }
        public static Task<string> LatestVersionAsync(string url)
        {
            return Task.Run(() =>
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create(url + "?t=" + DateTime.UtcNow.Ticks);   // skip caches
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.UserAgent = "Soundboard-updater";
                req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream()))
                {
                    var buf = new char[64];
                    int n = sr.Read(buf, 0, buf.Length);
                    return new string(buf, 0, Math.Max(0, n)).Trim();
                }
            });
        }

        // PowerShell that downloads the repo's ZIP into baseDir\smc-pad-soundboard and runs its build.ps1
        // (-Install when install is true). The old copy is only replaced after the download unpacked fine,
        // and build.ps1 compiles before it closes the running app, so a failed update leaves the app as it was.
        public static string GitHubScript(string baseDir, bool install)
        {
            string b = baseDir.Replace("'", "''");
            return
                "$Host.UI.RawUI.WindowTitle = 'Update Soundboard dari GitHub'; " +
                "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; " +
                "try { " +
                "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12; " +
                "$base = '" + b + "'; New-Item -ItemType Directory -Force $base | Out-Null; " +
                "$zip = Join-Path $base 'unduhan.zip'; $tmp = Join-Path $base 'baru'; $dst = Join-Path $base 'smc-pad-soundboard'; " +
                "Write-Host 'Download versi terbaru dari GitHub...'; " +
                "Invoke-WebRequest -UseBasicParsing -Uri '" + ZipUrl + "' -OutFile $zip; " +
                "if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }; " +
                "Expand-Archive -Path $zip -DestinationPath $tmp -Force; " +
                "$src = @(Get-ChildItem $tmp -Directory)[0].FullName; " +
                "if (-not (Test-Path (Join-Path $src 'build.ps1'))) { throw 'Isi download-annya gak lengkap (build.ps1 gak ada).' }; " +
                "if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }; " +
                "Move-Item $src $dst; Remove-Item $tmp -Recurse -Force; Remove-Item $zip -Force; " +
                "& (Join-Path $dst 'build.ps1')" + (install ? " -Install" : "") + "; Start-Sleep -Seconds 2 " +
                "} catch { Write-Host ''; Write-Host ('Update gagal: ' + $_) -ForegroundColor Red; Read-Host 'Tekan Enter buat nutup' }";
        }

        public static void StartGitHub()
        {
            string baseDir = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KnobMixer"), "sumber-github");
            string enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(GitHubScript(baseDir, true)));
            Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + enc)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetTempPath()
            });
        }
    }

    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "KnobMixer";
        static string Command { get { return "\"" + Application.ExecutablePath + "\" --autostart"; } }

        // Windows nyatet "dimatiin dari Settings/Task Manager" di sini. Byte pertama ganjil = dimatiin.
        const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

        public static bool IsOn()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    if (k == null || k.GetValue(Name) == null) return false;
                using (var a = Registry.CurrentUser.OpenSubKey(ApprovedKey))
                {
                    var b = a == null ? null : a.GetValue(Name) as byte[];
                    if (b != null && b.Length > 0 && (b[0] & 1) == 1) return false;
                }
                return true;
            }
            catch { return false; }
        }

        // Balikin null kalau berhasil, atau pesan error.
        public static string Set(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(Name, Command);
                    else if (k.GetValue(Name) != null) k.DeleteValue(Name);
                }
                // Dinyalain dari sini = lu sendiri yang minta, jadi catatan "dimatiin dari Settings" dihapus.
                using (var a = Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
                    if (a != null && a.GetValue(Name) != null) a.DeleteValue(Name);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        // Kalau Soundboard.exe yang terdaftar udah gak ada (exe-nya dipindah), alamatnya diganti ke exe ini.
        // Kalau masih ada, dibiarin: buka salinan lain gak boleh diam-diam mindahin nyala otomatis.
        public static void Heal()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    var v = k == null ? null : k.GetValue(Name) as string;
                    if (v == null || v == Command) return;
                    string old = v;
                    if (v.StartsWith("\""))
                    {
                        int end = v.IndexOf('"', 1);
                        old = end > 1 ? v.Substring(1, end - 1) : v.Trim('"');
                    }
                    if (!File.Exists(old)) k.SetValue(Name, Command);
                }
            }
            catch { }
        }
    }

    class TargetItem
    {
        public string Key, Name, Display;
        public override string ToString() { return Display; }
    }

    // ======================= Jembatan ke halaman soundboard =======================
    // ======================= MIDI Bluetooth (langsung lewat Windows) =======================
    // Port MIDI Bluetooth (BLE) cuma bisa dibuka lewat API Windows yang baru (WinRT), gak lewat winmm.
    // Dulu jembatannya app "Bt Midi Connector"; sekarang Knob Mixer buka sendiri. Port-nya dibuka sekali
    // terus dibiarin kebuka: kalau alatnya dimatiin / kejauhan terus nyala lagi, Windows nyambungin ulang sendiri
    // (udah dites: alat mati 15 detik, nyala lagi, pencetan langsung masuk lagi tanpa ngapa-ngapain).
    // Semua kerjaan Bluetooth jalan di belakang (gak nahan thread MIDI kabel), pakai batas waktu.

    // Bantuan buat API Windows (WinRT). Sengaja gak pakai AsTask()/ToArray() bawaan .NET: itu butuh Windows.winmd dari
    // Windows Software Development Kit pas compile. Dengan ini, compile cukup pakai file bawaan Windows
    // (System32\WinMetadata), jadi gak perlu pasang SDK.
    static class WinRt
    {
        public static Task<T> Run<T>(Windows.Foundation.IAsyncOperation<T> op)
        {
            var tcs = new TaskCompletionSource<T>();
            op.Completed = (o, status) =>
            {
                try
                {
                    if (status == Windows.Foundation.AsyncStatus.Completed) tcs.TrySetResult(o.GetResults());
                    else if (status == Windows.Foundation.AsyncStatus.Error) tcs.TrySetException(o.ErrorCode ?? new Exception("WinRT error"));
                    else tcs.TrySetCanceled();
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            };
            return tcs.Task;
        }

        public static byte[] Bytes(Windows.Storage.Streams.IBuffer buf)
        {
            var b = new byte[buf.Length];
            using (var r = Windows.Storage.Streams.DataReader.FromBuffer(buf)) r.ReadBytes(b);
            return b;
        }
    }

    class BleMidi
    {
        class Port
        {
            public string Id;
            public Windows.Devices.Midi.MidiInPort In;
            public MidiInput Dev;
            public Windows.Devices.Bluetooth.BluetoothLEDevice Ble;
            public int BleTries;           // berapa kali udah dicek, buat nyari alatnya lagi sesekali
            public bool Closed;
        }

        readonly object gate = new object();
        readonly Dictionary<string, Port> ports = new Dictionary<string, Port>();
        // Panggilan ke Windows yang belum kelar. Kalau ada yang nyangkut, pencarian berikutnya nungguin panggilan
        // yang sama (gak numpuk panggilan baru tiap 9 detik), dan hasilnya yang telat tetap kepake.
        // Tapi yang udah nyangkut lebih dari semenit ditinggal & dicoba panggilan baru: ada panggilan Windows
        // yang gak pernah kelar sama sekali (misal buka port pas alat Bluetooth-nya lagi putus).
        class Pending { public Task Task; public DateTime Started; }
        readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>();
        readonly Action<MidiInput, int> onData;
        readonly Action onChange;          // ada port baru / ilang / nyambung / putus
        int nextId = -100;                 // id palsu (negatif) biar gak bentrok sama nomor port winmm
        int scanning;                      // 1 = lagi nyari / buka port, jangan dobel
        int reopenWanted;                  // 1 = ada yang minta buka ulang semua (dikerjain walau lagi nyari)
        volatile bool closed;
        public string LastError;

        public BleMidi(Action<MidiInput, int> onData, Action onChange) { this.onData = onData; this.onChange = onChange; }

        // Cari port Bluetooth baru & buang yang udah gak ada. reopen = tutup semua dulu (abis sleep / "Cari ulang").
        // Permintaan buka ulang pas lagi nyari gak dibuang: pencarian yang lagi jalan ngulang sekali lagi.
        public void Scan(bool reopen)
        {
            if (closed) return;
            if (reopen) Interlocked.Exchange(ref reopenWanted, 1);
            if (Interlocked.CompareExchange(ref scanning, 1, 0) != 0) return;
            Task.Run(async () =>
            {
                try
                {
                    do
                    {
                        try { await ScanNow(Interlocked.Exchange(ref reopenWanted, 0) == 1); }
                        catch (Exception ex) { LastError = ex.Message; }
                    } while (!closed && Volatile.Read(ref reopenWanted) == 1);
                }
                finally
                {
                    Interlocked.Exchange(ref scanning, 0);
                    if (!closed && Volatile.Read(ref reopenWanted) == 1) Scan(false);
                }
            });
        }

        async Task ScanNow(bool reopen)
        {
            if (reopen) CloseAll(false);
            var list = await Call("list", () => WinRt.Run(Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                Windows.Devices.Midi.MidiInPort.GetDeviceSelector())), 8000);
            if (list == null) return;
            // Port Bluetooth asli Windows id-nya ada ".BLE" (port kabel udah diurus winmm).
            var found = list.Where(d => d.Id.IndexOf(".BLE", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            bool changed = reopen;
            List<Port> gone;
            lock (gate)
            {
                gone = ports.Values.Where(p => !found.Any(f => f.Id == p.Id)).ToList();
                foreach (var p in gone) ports.Remove(p.Id);
            }
            foreach (var p in gone) { Close(p); changed = true; }
            List<Windows.Devices.Enumeration.DeviceInformation> paired = null;
            foreach (var d in found)
            {
                if (closed) return;
                Port have;
                lock (gate) ports.TryGetValue(d.Id, out have);
                if (have != null)
                {
                    // Alatnya belum ketemu pas port-nya dibuka (Windows telat): dicari lagi tiap ±1,5 menit.
                    if (have.Ble == null && ++have.BleTries % 10 == 0)
                    {
                        if (paired == null) paired = await FindPaired();
                        if (await AttachBle(have, d.Name, paired)) changed = true;
                    }
                    continue;
                }
                Windows.Devices.Midi.MidiInPort port = null;
                string id = d.Id;
                try { port = await Call("in:" + id, () => WinRt.Run(Windows.Devices.Midi.MidiInPort.FromIdAsync(id)), 10000); }
                catch (Exception ex) { LastError = ex.Message; }
                if (port == null) continue;   // gagal / kelamaan: ditunggu lagi di pencarian berikutnya
                var p = new Port { Id = d.Id, In = port, Dev = new MidiInput(Interlocked.Decrement(ref nextId), d.Name) };
                var dev = p.Dev;
                port.MessageReceived += (s, e) => OnMessage(dev, e);
                // Alat Bluetooth-nya sendiri, buat tau lagi nyambung atau putus.
                if (paired == null) paired = await FindPaired();
                await AttachBle(p, d.Name, paired);
                bool keep;
                lock (gate) { keep = !closed; if (keep) ports[d.Id] = p; }
                if (!keep) { Close(p); return; }
                changed = true;
            }
            if (changed) Changed();
        }

        // Sambungin port ke alat Bluetooth-nya (namanya sama, atau nama port = nama alat + nomor).
        async Task<bool> AttachBle(Port p, string portName, List<Windows.Devices.Enumeration.DeviceInformation> paired)
        {
            try
            {
                var bd = paired.FirstOrDefault(x => !string.IsNullOrEmpty(x.Name) &&
                    (portName == x.Name || portName.StartsWith(x.Name + " ", StringComparison.OrdinalIgnoreCase)));
                if (bd == null) return false;
                string bid = bd.Id;
                var ble = await Call("ble:" + bid, () => WinRt.Run(Windows.Devices.Bluetooth.BluetoothLEDevice.FromIdAsync(bid)), 5000);
                if (ble == null) return false;
                bool ok;
                lock (gate) { ok = !closed && !p.Closed && p.Ble == null; if (ok) p.Ble = ble; }
                if (!ok) { try { ble.Dispose(); } catch { } return false; }
                ble.ConnectionStatusChanged += (s, o) => Changed();
                return true;
            }
            catch (Exception ex) { LastError = ex.Message; return false; }
        }

        void Changed()
        {
            var c = onChange;
            if (c != null && !closed) c();
        }

        // Panggilan ke Windows pakai batas waktu (null = kelamaan, gagal = lempar error).
        async Task<T> Call<T>(string key, Func<Task<T>> start, int ms) where T : class
        {
            Task<T> t;
            lock (gate)
            {
                Pending old;
                if (pending.TryGetValue(key, out old) && (old.Task.IsCompleted || DateTime.UtcNow - old.Started < TimeSpan.FromSeconds(60)))
                    t = (Task<T>)old.Task;
                else
                {
                    if (old != null) GC.KeepAlive(old.Task.ContinueWith(DisposeResult));   // kalau ujung-ujungnya kelar, langsung dilepas
                    t = start();
                    pending[key] = new Pending { Task = t, Started = DateTime.UtcNow };
                }
            }
            if (await Task.WhenAny(t, Task.Delay(ms)) != t) return null;
            lock (gate) { Pending cur; if (pending.TryGetValue(key, out cur) && cur.Task == t) pending.Remove(key); }
            return await t;
        }

        // Hasil panggilan yang telat kelar pas semuanya udah ditutup: langsung dilepas.
        static void DisposeResult(Task x)
        {
            try
            {
                if (x.IsFaulted) { GC.KeepAlive(x.Exception); return; }
                if (x.Status != TaskStatus.RanToCompletion) return;
                var d = x.GetType().GetProperty("Result").GetValue(x, null) as IDisposable;
                if (d != null) d.Dispose();
            }
            catch { }
        }

        async Task<List<Windows.Devices.Enumeration.DeviceInformation>> FindPaired()
        {
            try
            {
                var r = await Call("paired", () => WinRt.Run(Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                    Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromPairingState(true))), 5000);
                if (r != null) return r.ToList();
            }
            catch (Exception ex) { LastError = ex.Message; }
            return new List<Windows.Devices.Enumeration.DeviceInformation>();
        }

        // Jalan di thread punya Windows. Diterusin persis kayak pesan dari kabel (cuma knob, tombol, pad).
        void OnMessage(MidiInput dev, Windows.Devices.Midi.MidiMessageReceivedEventArgs e)
        {
            try
            {
                if (dev.Closed || closed) return;
                var raw = WinRt.Bytes(e.Message.RawData);
                if (raw.Length < 2) return;
                int kind = raw[0] & 0xF0;
                if (kind != 0xB0 && kind != 0x80 && kind != 0x90) return;
                onData(dev, raw[0] | (raw[1] << 8) | (raw.Length > 2 ? raw[2] << 16 : 0));
            }
            catch { }
        }

        // Nama port yang alatnya lagi beneran nyambung. Alat yang statusnya gak kebaca dianggap nyambung.
        public List<string> ConnectedNames()
        {
            var list = new List<string>();
            lock (gate)
                foreach (var p in ports.Values)
                {
                    bool on = true;
                    try { if (p.Ble != null) on = p.Ble.ConnectionStatus == Windows.Devices.Bluetooth.BluetoothConnectionStatus.Connected; }
                    catch { on = false; }
                    if (on) list.Add(p.Dev.Name);
                }
            return list;
        }

        // Buat --selftest: port Bluetooth yang lagi dipegang & statusnya.
        public string Describe()
        {
            var sb = new StringBuilder();
            lock (gate)
                foreach (var p in ports.Values)
                {
                    string st = "?";
                    try { if (p.Ble != null) st = p.Ble.ConnectionStatus.ToString(); } catch { }
                    sb.AppendLine(p.Dev.Name + " -> kebuka, alat " + st);
                }
            return sb.ToString();
        }

        void Close(Port p)
        {
            Windows.Devices.Bluetooth.BluetoothLEDevice ble;
            lock (gate) { p.Closed = true; ble = p.Ble; p.Ble = null; }
            try { p.Dev.Dispose(); } catch { }
            try { if (p.In != null) p.In.Dispose(); } catch { }
            try { if (ble != null) ble.Dispose(); } catch { }
        }

        public void CloseAll(bool forever)
        {
            if (forever) closed = true;
            List<Port> all;
            List<Task> left = null;
            lock (gate)
            {
                all = ports.Values.ToList();
                ports.Clear();
                if (forever) { left = pending.Values.Select(x => x.Task).ToList(); pending.Clear(); }
            }
            foreach (var p in all) Close(p);
            if (left != null) foreach (var t in left) t.ContinueWith(DisposeResult);
        }
    }

    // Server WebSocket kecil di localhost. Cuma bisa diakses dari PC ini sendiri, dan cuma halaman file lokal
    // (soundboard.html) yang boleh nyambung. Sambungan pertama harus diizinin dulu di Knob Mixer, habis itu
    // halaman dapet token yang disimpen, jadi gak ditanya lagi.
    class BridgeClient
    {
        public WebSocket Ws;
        public bool Authed;
        public bool SaidHello;   // udah kirim salam (token)
        public bool Denied;      // udah ditolak: jangan munculin dialog izin lagi buat sambungan ini
        public bool WantMidi;    // soundboard minta dioperin pencetan pad (biar Chrome gak usah pegang MIDI sendiri)
        public bool IsApp;       // halaman soundboard di dalam aplikasi (bukan tab Chrome)
        public int Queued;       // pesan yang lagi ngantre dikirim
        public readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
    }

    class Bridge
    {
        public const int Port = 47811;
        public readonly List<BridgeClient> Clients = new List<BridgeClient>();
        public Action<BridgeClient, Dictionary<string, object>> OnMessage;
        public Action<BridgeClient> OnDisconnect;
        public string Error;
        HttpListener listener;
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        // Dipanggil dari thread UI, jadi semua lanjutan async-nya balik ke thread UI juga.
        // Kalau gagal (misal port lagi dipakai pas login), Knob Mixer nyoba lagi tiap 3 detik.
        public bool Start()
        {
            Stop();
            try
            {
                listener = new HttpListener();
                listener.Prefixes.Add("http://localhost:" + Port + "/");
                listener.Start();
            }
            catch (Exception ex) { Error = ex.Message; listener = null; return false; }
            Error = null;
            AcceptLoop(listener);
            return true;
        }

        public void Stop()
        {
            try { if (listener != null) listener.Close(); } catch { }
            listener = null;
        }

        public bool Running
        {
            get { try { return listener != null && listener.IsListening; } catch { return false; } }
        }

        public bool AnyAuthed
        {
            get { return Clients.Any(c => c.Authed && c.Ws.State == WebSocketState.Open); }
        }

        // Website biasa (http/https) ditolak. Halaman file lokal ngirim Origin "null" atau "file://".
        static bool OriginOk(string origin)
        {
            return origin == null || origin == "null" || origin.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
        }

        static bool KnownToken(string token)
        {
            return !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(Store.Token) && token == Store.Token;
        }

        async void AcceptLoop(HttpListener l)
        {
            while (true)
            {
                HttpListenerContext ctx = null;
                bool failed = false;
                try { ctx = await l.GetContextAsync(); }
                catch { failed = true; }
                if (failed)
                {
                    bool alive;
                    try { alive = l.IsListening; } catch { alive = false; }
                    if (!alive) return;              // listener ditutup
                    await Task.Delay(500);           // error sesaat: jangan berhenti, coba terima lagi
                    continue;
                }
                try
                {
                    // Connections that haven't been allowed yet are capped. A page that already has the key (the soundboard
                    // inside the app, or a paired Chrome tab) sends it in the address and always gets in: pages that never
                    // say hello may fill the waiting slots, but must not be able to lock the real soundboard out.
                    bool known = KnownToken(ctx.Request.QueryString["token"]);
                    bool tooMany = !known && Clients.Count(x => !x.Authed) >= 8;
                    if (ctx.Request.IsWebSocketRequest && OriginOk(ctx.Request.Headers["Origin"]) && !tooMany) Serve(ctx);
                    else { ctx.Response.StatusCode = 403; ctx.Response.Close(); }
                }
                catch { }
            }
        }

        async void Serve(HttpListenerContext ctx)
        {
            HttpListenerWebSocketContext wsc;
            try { wsc = await ctx.AcceptWebSocketAsync(null); }
            catch { try { ctx.Response.Abort(); } catch { } return; }
            var c = new BridgeClient { Ws = wsc.WebSocket };
            Clients.Add(c);
            KickIfSilent(c);
            var buf = new byte[16384];
            try
            {
                while (c.Ws.State == WebSocketState.Open)
                {
                    var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await c.Ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(buf, 0, r.Count);
                        if (ms.Length > 256 * 1024) throw new InvalidDataException("pesan kegedean");
                    } while (!r.EndOfMessage);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        try { await c.Ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
                        break;
                    }
                    if (r.MessageType != WebSocketMessageType.Text) continue;
                    Dictionary<string, object> msg = null;
                    try { msg = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(ms.ToArray())); } catch { }
                    // Satu perintah yang error gak boleh mutusin sambungannya: catat, lanjut.
                    try { if (msg != null && OnMessage != null) OnMessage(c, msg); }
                    catch (Exception ex) { Program.LogError(ex); }
                }
            }
            catch { }
            Clients.Remove(c);
            if (OnDisconnect != null) OnDisconnect(c);
            try { c.Ws.Dispose(); } catch { }
        }

        // Sambungan yang gak kirim salam dalam 15 detik diputus.
        async void KickIfSilent(BridgeClient c)
        {
            await Task.Delay(15000);
            if (!c.SaidHello && c.Ws.State == WebSocketState.Open) { try { c.Ws.Abort(); } catch { } }
        }

        public async void Send(BridgeClient c, object payload)
        {
            if (c.Ws.State != WebSocketState.Open) return;
            // Halaman yang macet (tab dibekukan browser) gak boleh bikin antrean numpuk terus: putusin aja,
            // nanti halamannya nyambung ulang sendiri.
            if (c.Queued > 50) { try { c.Ws.Abort(); } catch { } return; }
            byte[] bytes;
            try { bytes = Encoding.UTF8.GetBytes(Json.Serialize(payload)); } catch { return; }
            c.Queued++;
            await c.SendLock.WaitAsync();
            try
            {
                using (var cts = new CancellationTokenSource(5000))
                    await c.Ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token);
            }
            catch { try { c.Ws.Abort(); } catch { } }
            finally { c.Queued--; c.SendLock.Release(); }
        }

        public void Broadcast(object payload)
        {
            foreach (var c in Clients.ToArray()) if (c.Authed) Send(c, payload);
        }

        public static string Str(Dictionary<string, object> m, string key)
        {
            object o;
            return m.TryGetValue(key, out o) && o != null ? Convert.ToString(o) : "";
        }
        public static int Int(Dictionary<string, object> m, string key)
        {
            object o;
            try { return m.TryGetValue(key, out o) && o != null ? Convert.ToInt32(o) : -1; } catch { return -1; }
        }
        public static float Flt(Dictionary<string, object> m, string key)
        {
            object o;
            try { return m.TryGetValue(key, out o) && o != null ? Convert.ToSingle(o) : -1f; } catch { return -1f; }
        }
    }

    class MainForm : Form
    {
        public static readonly Color Accent = Color.FromArgb(255, 63, 208);
        static readonly Color Bg = Color.FromArgb(17, 17, 23);
        static readonly Color RowBg = Color.FromArgb(26, 26, 34);
        static readonly Color RowActive = Color.FromArgb(58, 24, 66);
        static readonly Color InputBg = Color.FromArgb(14, 14, 19);
        static readonly Color Fg = Color.FromArgb(236, 236, 241);
        static readonly Color Muted = Color.FromArgb(139, 139, 153);
        static readonly string[] KnobNames = { "RATE", "SWING", "TEMPO", "LATCH", "", "", "", "" };
        const string NotRunning = " (lagi gak jalan)";
        const string DefaultHint = "Aplikasi baru muncul di daftar setelah pernah bunyi (sama kayak Volume Mixer). "
            + "Tutup jendela ini = tetap jalan di tray (ikon pojok kanan bawah). Klik kanan ikonnya → Keluar buat nutup beneran.";

        readonly Knob[] knobs = new Knob[8];
        readonly Panel[] rows = new Panel[8];
        readonly ComboBox[] combos = new ComboBox[8];
        readonly LevelBar[] bars = new LevelBar[8];
        readonly Label[] pcts = new Label[8];
        readonly Label[] ccLabels = new Label[8];
        readonly Button[] learnBtns = new Button[8];
        readonly ToolTip tips = new ToolTip();
        readonly HashSet<string> wizUsed = new HashSet<string>();

        // MIDI dibuka/ditutup di thread sendiri: kalau layanan MIDI Windows lagi macet, jendela, tray, knob volume,
        // dan jembatan ke soundboard tetap jalan. Daftar jalur yang kebuka cuma disentuh thread MIDI;
        // thread UI cuma dapet salinan nama-namanya (openNames).
        readonly List<MidiInput> midiInputs = new List<MidiInput>();   // milik thread MIDI
        string midiOpenSig = "";                                        // milik thread MIDI: daftar alat pas terakhir dibuka
        readonly object midiReqLock = new object();
        readonly AutoResetEvent midiKick = new AutoResetEvent(false);
        int midiReq;                        // 1 = cek alat yang dicabut, 2 = buka ulang semua, 4 = tutup semua & berhenti
        volatile bool midiWorking;
        long midiWorkStart;
        Thread midiThread;
        string[] openNames = new string[0]; // UI: nama jalur MIDI yang lagi kebuka
        BleMidi ble;                        // port MIDI Bluetooth (dibuka langsung lewat Windows)
        SoundboardForm sbWin;               // jendela soundboard di dalam aplikasi
        int midiChecks;                     // thread MIDI: hitungan cek, buat jadwal nyari port Bluetooth
        string lastMidiNames = "";          // thread MIDI: daftar jalur yang terakhir dikabarin ke UI
        bool bleReopenNext;                 // UI: abis bangun dari sleep, port Bluetooth ikut dibuka ulang
        bool midiStuckShown;
        DateTime devStormStart;
        List<AudioSession> sessions = new List<AudioSession>();
        IAudioEndpointVolume master;
        Label statusLbl, lastLbl, hintLbl;
        Button wizBtn;
        NotifyIcon tray;
        Osd osd;
        System.Windows.Forms.Timer refreshTimer, uiTimer;
        bool building, reallyExit, balloonShown;
        bool closeClicked;                  // the user is closing the window (X / Alt+F4): hide it, don't exit
        int wizIndex = -1, learnIndex = -1;
        // Tombol bawah SMC-PAD (hasil rekaman): ● CC29, ‖ CC28, ▶ CC27, ∨ CC26, ∧ CC25, semua channel 1.
        static readonly string[] BtnNames = { "●", "‖", "▶", "∨", "∧" };
        static readonly int[] BtnDefaultCc = { 29, 28, 27, 26, 25 };
        static readonly string[] BtnDefaultAction = { "stop", "playpause", "playpause", "prev", "next" };
        readonly MediaButton[] buttons = new MediaButton[5];
        int btnLearn = -1;
        // Jalur yang "megang" tiap CC. Kiriman yang sama dari jalur lain (misal Bluetooth yang telat) diabaikan.
        readonly Dictionary<string, KeyValuePair<MidiInput, long>> ccOwner = new Dictionary<string, KeyValuePair<MidiInput, long>>();
        [DllImport("user32.dll")] static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        string lastSig = null;
        float scale = 1f;
        Bridge bridge;
        string bridgeError, midiText = "";
        float sbVolume = -1;                // volume soundboard terakhir yang dilaporin halamannya
        bool pairingPrompt;
        readonly List<BridgeClient> waiting = new List<BridgeClient>();
        bool allowShow;                     // false = mulai diem-diem di tray
        System.Windows.Forms.Timer midiRetry;   // buka ulang MIDI 3 detik abis alat terakhir kali dicolok/dicabut/bangun dari sleep
        System.Windows.Forms.Timer midiQuick;   // abis alat dicabut: langsung lepas jalur ke alat yang udah gak ada
        DateTime pairBlockUntil = DateTime.MinValue;   // abis klik "No", jangan nanya izin lagi sebentar
        int pairDenials;                    // berapa kali berturut-turut klik "No"
        int lastRefreshTick;                // kapan terakhir daftar aplikasi dibaca
        CheckBox autoChk;
        string autoError;                   // error terakhir pas ngubah nyala otomatis

        int S(int px) { return (int)Math.Round(px * scale); }

        public MainForm() : this(false, false) { }

        // quiet = dinyalain otomatis pas login: jangan munculin notifikasi.
        public MainForm(bool startVisible, bool quiet)
        {
            allowShow = startVisible;
            if (!Program.Snapshotting) AutoStart.Heal();
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;   // sekalian bikin handle jendela dari awal
            AutoScaleMode = AutoScaleMode.None;
            Text = "Knob Mixer · SMC-PAD";
            BackColor = Bg;
            ForeColor = Fg;
            Font = new Font("Segoe UI", 10f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Icon = MakeIcon();

            for (int i = 0; i < 8; i++) knobs[i] = new Knob();
            knobs[0].Target = "#master";              // bawaan: knob 1 = volume utama Windows
            knobs[0].Label = "Volume utama Windows";
            for (int i = 0; i < buttons.Length; i++)
                buttons[i] = new MediaButton { Cc = BtnDefaultCc[i], Ch = 1, Action = BtnDefaultAction[i] };
            Store.Load(knobs, buttons);

            BuildUi();
            osd = new Osd(scale);

            tray = new NotifyIcon { Icon = Icon, Text = "Soundboard", Visible = true };
            var menu = new ContextMenuStrip();
            var openItem = new ToolStripMenuItem("Buka Soundboard");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += delegate { ShowSoundboard(); };
            menu.Items.Add(openItem);
            menu.Items.Add("Pengaturan knob (jendela lama)", null, delegate { ShowMain(); });
            var autoItem = new ToolStripMenuItem("Nyala otomatis pas Windows nyala");
            autoItem.Click += delegate { SetAutoStart(!AutoStart.IsOn()); };
            menu.Items.Add(autoItem);
            updateItem = new ToolStripMenuItem("Update aplikasi");
            updateItem.Click += delegate { StartUpdate(); };
            menu.Items.Add(updateItem);
            menu.Opening += delegate { autoItem.Checked = AutoStart.IsOn(); CheckUpdate(); MaybeCheckGitHub(true); };
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Keluar", null, delegate { reallyExit = true; Close(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowSoundboard(); };

            RefreshSessions(true);
            UpdateLevels();
            // Jalur MIDI yang mati sendiri (alat ilang, layanan MIDI Windows restart): buka ulang bentar lagi.
            MidiInput.OnLost = m =>
            {
                try { BeginInvoke(new Action(() => { if (midiRetry != null && !midiRetry.Enabled) midiRetry.Start(); })); } catch { }
            };
            midiText = "Nyari controller MIDI…";
            // Bluetooth nyambung / putus / port baru: thread MIDI ngecek ulang daftar jalur.
            ble = new BleMidi(OnMidiRaw, () => RequestMidi(1));
            midiThread = new Thread(MidiLoop) { IsBackground = true, Name = "MIDI" };
            midiThread.Start();
            OpenMidi();

            bridge = new Bridge();
            bridge.OnMessage = OnBridgeMessage;
            bridge.OnDisconnect = c => { waiting.Remove(c); UpdateStatus(); };
            if (!bridge.Start()) bridgeError = bridge.Error;

            // Alat dicolok/dicabut: Windows ngirim banyak kabar beruntun.
            // 1) Sebentar abis kabar itu: jalur ke alat yang udah dicabut langsung dilepas. Pegangan ke alat yang
            //    udah gak ada bisa bikin layanan MIDI Windows (dan app lain yang pakai MIDI, kayak Chrome) ketahan.
            // 2) Kalau udah 3 detik gak ada kabar lagi (Windows & Chrome kelar ngurus alatnya): baru buka ulang semua.
            //    Tetap dibuka ulang walau daftar namanya sama, soalnya cabut-colok cepet bikin jalur lama mati.
            midiQuick = new System.Windows.Forms.Timer { Interval = 400 };
            midiQuick.Tick += delegate { midiQuick.Stop(); RequestMidi(1); };
            midiRetry = new System.Windows.Forms.Timer { Interval = 3000 };
            midiRetry.Tick += delegate { midiRetry.Stop(); OpenMidi(bleReopenNext); bleReopenNext = false; };
            UpdateStatus();

            refreshTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            refreshTimer.Tick += delegate
            {
                RefreshSessions(false);
                // Alat MIDI dicolok/dicabut tanpa kabar dari Windows (misal Bluetooth nyambung ulang):
                // thread MIDI ngecek daftar alatnya. Kalau berubah, nanti dibuka ulang 3 detik lagi.
                RequestMidi(1);
                // Thread MIDI nyangkut kelamaan di panggilan ke Windows: kasih tau, jangan diem-diem aja.
                if (midiWorking && !midiStuckShown &&
                    Stopwatch.GetTimestamp() - Interlocked.Read(ref midiWorkStart) > Stopwatch.Frequency * 10)
                {
                    midiStuckShown = true;
                    midiText = "MIDI Windows lagi macet. Cabut-colok alatnya, atau tutup & buka lagi Knob Mixer.";
                    UpdateStatus();
                }
                // Jembatan ke soundboard gagal jalan (misal port lagi dipakai pas login) atau mati: coba lagi.
                if (bridge != null && !bridge.Running && bridge.Start()) { bridgeError = null; UpdateStatus(); }
                CheckSoundboardAlive();
                // Ada kode baru di folder project? (tiap ±30 detik; cuma liat tanggal file, ringan)
                if (++updTick % 10 == 0 && CheckUpdate()) PushState();
                MaybeCheckGitHub(false);   // GitHub installs only; cheap no-op until it is time
            };
            CheckUpdate();
            refreshTimer.Start();
            uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            uiTimer.Tick += delegate { UpdateLevels(); };
            uiTimer.Start();

            // Halaman soundboard di dalam aplikasi. Kuncinya dikasih langsung, jadi gak perlu klik izin.
            if (!Program.Snapshotting)
            {
                if (string.IsNullOrEmpty(Store.Token)) { Store.Token = NewToken(); SaveSettings(); }
                MakeSoundboard();
                // Dibuka sendiri sama lu (bukan pas Windows nyala): jendelanya langsung muncul.
                if (!quiet && !startVisible) sbWin.ShowFront();
            }
            // Exe-nya diklik lagi pas udah jalan: munculin jendela Soundboard.
            try
            {
                if (Program.ShowEvent != null)
                    ThreadPool.RegisterWaitForSingleObject(Program.ShowEvent, (st, timedOut) =>
                    {
                        try { BeginInvoke(new Action(ShowSoundboard)); } catch { }
                    }, null, -1, false);
            }
            catch { }
        }

        void MakeSoundboard()
        {
            if (sbWin != null) { try { sbWin.CloseForReal(); sbWin.Dispose(); } catch { } }
            sbWin = new SoundboardForm(Icon);
            sbWin.OnReady = () => { NotifyMoved(); UpdateStatus(); };
            sbWin.OnFirstHide = () => tray.ShowBalloonTip(5000, "Soundboard masih jalan",
                "Pad & knob tetap jalan di belakang. Klik dua kali ikon ini buat buka lagi. Klik kanan → Keluar buat nutup beneran.", ToolTipIcon.Info);
            sbWin.Start(Store.Token, Environment.GetCommandLineArgs().Contains("--devtools"));
        }

        void ShowSoundboard()
        {
            if (Program.Snapshotting) { ShowMain(); return; }
            // Jendelanya sempet ketutup beneran dari luar: bikin baru.
            if (sbWin == null || sbWin.IsDisposed) MakeSoundboard();
            if (sbWin.Error == null) { sbWin.ShowFront(); return; }
            ShowMain();
            osd.ShowInfo("Jendela soundboard gagal kebuka", sbWin.Error + " Lagi dicoba buka lagi…");
            sbWin.RetryNow();
        }

        // Halaman soundboard di aplikasi harusnya selalu nyambung ke jembatan. Kalau lebih dari 30 detik gak
        // nyambung (halamannya macet di dalam, padahal mesinnya gak crash), dimuat ulang. Kalau keulang terus,
        // jedanya makin panjang (30 detik, 1 menit, 2 menit, … maks ±16 menit).
        DateTime appMissingSince = DateTime.MinValue;
        int appReloads;
        void CheckSoundboardAlive()
        {
            if (sbWin == null || sbWin.IsDisposed || !sbWin.Ready || bridge == null || !bridge.Running)
            {
                appMissingSince = DateTime.MinValue;
                return;
            }
            if (bridge.Clients.Any(c => c.Authed && c.IsApp && c.Ws.State == WebSocketState.Open))
            {
                appMissingSince = DateTime.MinValue;
                appReloads = 0;
                return;
            }
            var now = DateTime.UtcNow;
            if (appMissingSince == DateTime.MinValue) { appMissingSince = now; return; }
            if (now - appMissingSince < TimeSpan.FromSeconds(30 << Math.Min(appReloads, 5))) return;
            Program.LogError(new Exception("Halaman soundboard gak nyambung ke Knob Mixer, dimuat ulang"));
            appReloads++;
            appMissingSince = now;
            sbWin.ReloadPage();
        }

        // Soundboard udah kebuka di dalam aplikasi: tab Chrome soundboard yang lama disuruh mundur
        // (biar gak bunyi dobel), tapi masih boleh nyimpen backup.
        void NotifyMoved()
        {
            if (bridge == null) return;
            foreach (var c in bridge.Clients.ToArray())
                if (c.Authed && !c.IsApp)
                {
                    c.WantMidi = false;
                    bridge.Send(c, new Dictionary<string, object> { { "t", "moved" } });
                }
        }
        bool InApp { get { return sbWin != null && sbWin.Ready; } }

        // Jendela gak langsung muncul pas program dibuka (jalan di tray), kecuali dibuka dari ikon tray.
        // Windows ngabarin pas ada alat dicolok/dicabut atau PC bangun dari sleep: buka ulang MIDI sebentar lagi.
        protected override void WndProc(ref Message m)
        {
            // X button / Alt+F4 / taskbar "Close window" arrive as WM_SYSCOMMAND + SC_CLOSE, which sends WM_CLOSE
            // synchronously. Remember that while it runs: OnFormClosing only hides the window for this, never for a
            // plain WM_CLOSE from outside (build.ps1 closing the app for an update). CloseReason can't tell them
            // apart: after one X click, WinForms keeps reporting UserClosing for every later WM_CLOSE too.
            const int WM_SYSCOMMAND = 0x0112, SC_CLOSE = 0xF060;
            if (m.Msg == WM_SYSCOMMAND && (m.WParam.ToInt64() & 0xFFF0) == SC_CLOSE)
            {
                closeClicked = true;
                try { base.WndProc(ref m); }
                finally { closeClicked = false; }
                return;
            }
            base.WndProc(ref m);
            const int WM_DEVICECHANGE = 0x0219, WM_POWERBROADCAST = 0x0218;
            long wp = m.WParam.ToInt64();
            bool resumed = m.Msg == WM_POWERBROADCAST && (wp == 0x12 /* RESUMEAUTOMATIC */ || wp == 0x7 /* RESUMESUSPEND */);
            if (resumed) bleReopenNext = true;   // abis sleep: port Bluetooth juga dibuka ulang biar pasti seger
            if (midiRetry != null && (m.Msg == WM_DEVICECHANGE || resumed))
            {
                // Tiap kabar baru: tunggu 3 detik lagi dari awal. Tapi kalau kabarnya gak berhenti-berhenti
                // (misal ada alat lain yang putus-nyambung terus), maksimal ditunda 10 detik.
                if (!midiRetry.Enabled) devStormStart = DateTime.UtcNow;
                if ((DateTime.UtcNow - devStormStart).TotalSeconds < 10) { midiRetry.Stop(); midiRetry.Start(); }
                if (!midiQuick.Enabled) midiQuick.Start();
            }
        }

        // ---------- thread MIDI ----------
        void RequestMidi(int what)
        {
            lock (midiReqLock) midiReq |= what;
            midiKick.Set();
        }

        void MidiLoop()
        {
            while (true)
            {
                midiKick.WaitOne();
                int req;
                lock (midiReqLock) { req = midiReq; midiReq = 0; }
                if ((req & 4) != 0)
                {
                    foreach (var m in midiInputs) { try { m.Dispose(); } catch { } }
                    midiInputs.Clear();
                    try { ble.CloseAll(true); } catch { }
                    return;
                }
                if (req == 0) continue;
                Interlocked.Exchange(ref midiWorkStart, Stopwatch.GetTimestamp());
                midiWorking = true;
                try
                {
                    if ((req & 2) != 0) MidiReopenWork((req & 16) != 0);
                    else MidiCheckWork(++midiChecks % 3 == 0);   // port Bluetooth baru dicari tiap ±9 detik
                }
                catch (Exception ex) { Program.LogError(ex); }
                finally { midiWorking = false; }
            }
        }

        // Thread MIDI: semua jalur yang lagi nyambung (kabel + Bluetooth).
        string[] AllMidiNames()
        {
            var names = midiInputs.Select(x => x.Name).ToList();
            try { names.AddRange(ble.ConnectedNames()); } catch { }
            return names.ToArray();
        }

        static string MidiSummary(string[] names, List<string> failed)
        {
            string text = names.Length > 0 ? "MIDI nyambung: " + string.Join(", ", names)
                        : "Belum ada controller MIDI yang nyambung. Colok kabelnya, atau nyalain alatnya buat Bluetooth.";
            if (failed != null && failed.Count > 0) text += "   ·   Gagal: " + string.Join(", ", failed.ToArray());
            return text;
        }

        static string SigOf(IEnumerable<MidiInput> list)
        {
            return string.Concat(list.Select(d => d.Name + "|").ToArray());
        }

        // Thread MIDI: tutup semua jalur kabel, buka ulang semua yang ada sekarang. Port Bluetooth dibiarin
        // (Windows yang ngurus nyambung ulangnya), kecuali bleToo (abis sleep / tombol "Cari ulang").
        void MidiReopenWork(bool bleToo)
        {
            foreach (var m in midiInputs) { try { m.Dispose(); } catch { } }
            midiInputs.Clear();
            var failed = new List<string>();
            var all = MidiInput.List();
            midiOpenSig = SigOf(all);
            foreach (var m in all)
            {
                m.OnData = OnMidiRaw;
                if (m.Open()) midiInputs.Add(m);
                else failed.Add(m.Name + (m.Error == WinMM.MMSYSERR_ALLOCATED ? " (lagi dipakai app lain)" : " (error " + m.Error + ")"));
            }
            ble.Scan(bleToo);
            var names = AllMidiNames();
            lastMidiNames = string.Join("|", names);
            PostMidi(names, MidiSummary(names, failed), false);
        }

        // Thread MIDI: alat yang udah gak ada di daftar Windows langsung dilepas (pegangan ke alat yang udah
        // gak ada bisa bikin layanan MIDI Windows ketahan). Jalur yang masih ada (misal Bluetooth pas USB dicabut)
        // dibiarin jalan. Kalau daftarnya berubah, thread UI nanti minta buka ulang semua.
        void MidiCheckWork(bool bleScan)
        {
            var all = MidiInput.List();
            var present = new HashSet<string>(all.Select(d => d.Name));
            var gone = new List<string>();
            for (int i = midiInputs.Count - 1; i >= 0; i--)
            {
                if (present.Contains(midiInputs[i].Name)) continue;
                gone.Add(midiInputs[i].Name);
                try { midiInputs[i].Dispose(); } catch { }
                midiInputs.RemoveAt(i);
            }
            bool changed = SigOf(all) != midiOpenSig;
            if (bleScan) ble.Scan(false);
            // Bluetooth nyambung / putus juga ngubah daftar jalur yang aktif.
            var names = AllMidiNames();
            string joined = string.Join("|", names);
            if (gone.Count == 0 && !changed && joined == lastMidiNames) return;
            lastMidiNames = joined;
            string text = gone.Count > 0
                ? "Alat dicabut: " + string.Join(", ", gone.ToArray()) +
                  (names.Length > 0 ? "   ·   Masih nyambung: " + string.Join(", ", names) : "   ·   Colok lagi, nanti nyambung sendiri.")
                : MidiSummary(names, null);
            PostMidi(names, text, changed);
        }

        void PostMidi(string[] names, string text, bool listChanged)
        {
            try { BeginInvoke(new Action(() => ApplyMidi(names, text, listChanged))); } catch { }
        }

        // Thread UI: terima hasil dari thread MIDI.
        void ApplyMidi(string[] names, string text, bool listChanged)
        {
            openNames = names;
            if (text != null) midiText = text;
            // Jalur berubah: lupain siapa "pemegang" tiap CC, biar jalur baru langsung kebaca.
            ccOwner.Clear();
            foreach (var b in buttons) b.Down = false;
            midiStuckShown = false;
            if (listChanged && midiRetry != null && !midiRetry.Enabled) midiRetry.Start();
            UpdateStatus();
        }

        protected override void SetVisibleCore(bool value)
        {
            if (!allowShow) value = false;
            base.SetVisibleCore(value);
        }

        public void AllowShow() { allowShow = true; }

        // ---------- bikin tampilan ----------
        void BuildUi()
        {
            var title = new Label { Text = "Knob Mixer", Font = new Font("Segoe UI", 15f, FontStyle.Bold), AutoSize = true, Location = new Point(S(18), S(12)) };
            var sub = new Label { Text = "Puter knob di SMC-PAD buat ngatur volume aplikasi Windows, kayak Volume Mixer.", ForeColor = Muted, AutoSize = true, Location = new Point(S(20), S(46)) };
            statusLbl = new Label { ForeColor = Muted, Font = new Font("Segoe UI", 9f), Location = new Point(S(20), S(72)), Size = new Size(S(684), S(20)), AutoEllipsis = true };
            autoChk = new CheckBox { Text = "Nyala otomatis pas Windows nyala", AutoSize = true, ForeColor = Muted,
                                     Font = new Font("Segoe UI", 9f), Location = new Point(S(470), S(20)), Checked = AutoStart.IsOn() };
            autoChk.Click += delegate { SetAutoStart(autoChk.Checked); };
            Controls.AddRange(new Control[] { title, sub, statusLbl, autoChk });

            for (int i = 0; i < 8; i++)
            {
                int n = i;   // salinan per baris, biar tiap tombol nyimpen nomornya sendiri
                var row = new Panel { Location = new Point(S(16), S(100) + i * S(50)), Size = new Size(S(688), S(44)), BackColor = RowBg };
                var badge = new Badge { Text = (n + 1).ToString(), Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), Location = new Point(S(8), S(7)), Size = new Size(S(30), S(30)) };
                var name = new Label { Text = KnobNames[n], ForeColor = Muted, Font = new Font("Segoe UI", 8f), Location = new Point(S(42), S(14)), Size = new Size(S(50), S(18)) };
                var cb = new ComboBox
                {
                    DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = InputBg, ForeColor = Fg,
                    Location = new Point(S(94), S(9)), Width = S(244), DropDownWidth = S(320), MaxDropDownItems = 16
                };
                cb.SelectedIndexChanged += delegate { OnTargetPicked(n); };
                var bar = new LevelBar { Location = new Point(S(350), S(13)), Size = new Size(S(150), S(18)) };
                var pct = new Label { TextAlign = ContentAlignment.MiddleRight, Font = new Font("Segoe UI", 9f), Location = new Point(S(502), S(12)), Size = new Size(S(46), S(20)) };
                var ccl = new Label { ForeColor = Muted, Font = new Font("Consolas", 8.5f), Location = new Point(S(554), S(14)), Size = new Size(S(70), S(18)), Cursor = Cursors.Hand };
                ccl.Click += delegate { ToggleMode(n); };
                tips.SetToolTip(ccl, "abs = knob biasa (ada mentoknya). rel = knob yang bisa muter terus.\nKlik buat ganti kalau volumenya loncat-loncat pas knob diputer.");
                var btn = MakeButton("Pasang", false);
                btn.Font = new Font("Segoe UI", 9f);
                btn.Location = new Point(S(626), S(8));
                btn.Size = new Size(S(56), S(28));
                btn.Click += delegate { ToggleLearn(n); };
                tips.SetToolTip(btn, "Klik, terus puter knob yang mau dipasang ke baris ini.");
                row.Controls.AddRange(new Control[] { badge, name, cb, bar, pct, ccl, btn });
                Controls.Add(row);
                rows[n] = row; combos[n] = cb; bars[n] = bar; pcts[n] = pct; ccLabels[n] = ccl; learnBtns[n] = btn;
            }

            int y = S(100) + 8 * S(50) + S(6);
            wizBtn = MakeButton("Mapping knob 1–8", true);
            wizBtn.Location = new Point(S(16), y);
            wizBtn.Size = new Size(S(170), S(34));
            wizBtn.Click += delegate { ToggleWizard(); };
            var refresh = MakeButton("Refresh", false);
            refresh.Location = new Point(S(194), y);
            refresh.Size = new Size(S(96), S(34));
            refresh.Click += delegate { OpenMidi(true); RefreshSessions(true); UpdateLevels(); };
            tips.SetToolTip(refresh, "Sambung ulang ke controller & baca ulang daftar aplikasi.");
            lastLbl = new Label { Text = "Sinyal terakhir: —", ForeColor = Muted, Font = new Font("Segoe UI", 9f), Location = new Point(S(302), y + S(8)), Size = new Size(S(402), S(20)), AutoEllipsis = true };
            hintLbl = new Label { ForeColor = Muted, Font = new Font("Segoe UI", 9f), Location = new Point(S(18), y + S(44)), Size = new Size(S(686), S(40)) };
            Controls.AddRange(new Control[] { wizBtn, refresh, lastLbl, hintLbl });
            ClientSize = new Size(S(720), y + S(92));

            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { wizIndex = -1; learnIndex = -1; btnLearn = -1; UpdateWizardUi(); } };
            UpdateWizardUi();
            UpdateCcLabels();
        }

        Button MakeButton(string text, bool primary)
        {
            var b = new Button
            {
                Text = text, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false, Cursor = Cursors.Hand,
                BackColor = primary ? Accent : Color.FromArgb(35, 35, 45),
                ForeColor = primary ? Color.FromArgb(26, 0, 22) : Fg
            };
            b.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(50, 50, 62);
            b.FlatAppearance.BorderSize = 1;
            if (primary) b.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            return b;
        }

        // Ikon tray: versi biasa, sama versi bertitik hijau pas soundboard udah nyambung.
        static readonly Icon IconLinked = MakeIcon(true);
        static Icon MakeIcon(bool linked)
        {
            var ic = MakeIcon();
            if (!linked) return ic;
            var bmp = ic.ToBitmap();
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(Color.FromArgb(17, 17, 23))) g.FillEllipse(b, 17, 17, 15, 15);
                using (var b = new SolidBrush(Color.FromArgb(61, 220, 132))) g.FillEllipse(b, 19, 19, 11, 11);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        static Icon MakeIcon()
        {
            var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(Accent)) g.FillEllipse(b, 2, 2, 28, 28);
                using (var b = new SolidBrush(Color.FromArgb(30, 30, 38))) g.FillEllipse(b, 7, 7, 18, 18);
                using (var pen = new Pen(Color.White, 3f)) { pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; g.DrawLine(pen, 16, 16, 16, 9); }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        // ---------- daftar aplikasi ----------
        void RefreshSessions(bool force)
        {
            lastRefreshTick = Environment.TickCount;
            var oldSessions = sessions;
            var oldMaster = master;
            try { sessions = AudioApi.GetSessions(); } catch { sessions = new List<AudioSession>(); }
            try { master = AudioApi.GetMasterEndpoint(); } catch { master = null; }
            // Objek audio yang lama dilepas sekarang, gak nunggu garbage collector (biar gak bocor pelan-pelan).
            foreach (var s in oldSessions) AudioApi.Rel(s.Vol);
            AudioApi.Rel(oldMaster);
            string sig = string.Join("|", sessions.Select(s => s.Key + "=" + s.Label).Distinct().OrderBy(x => x).ToArray());
            if (force || (sig != lastSig && !combos.Any(c => c.DroppedDown)))
            {
                lastSig = sig;
                RebuildCombos();
            }
        }

        // Baca ulang daftar aplikasi paling sering sekali per detik. Knob yang diputer ke aplikasi yang gak jalan
        // ngirim puluhan sinyal per detik, dan baca ulang tiap sinyal bikin semuanya ngelag.
        void RefreshThrottled()
        {
            if (Environment.TickCount - lastRefreshTick >= 1000) RefreshSessions(false);
        }

        // Aplikasi yang lagi punya suara (satu per aplikasi), urut abjad.
        List<AudioSession> AppList()
        {
            return sessions.Where(s => s.Key != "#system").GroupBy(s => s.Key).Select(g => g.First())
                           .OrderBy(s => s.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        void RebuildCombos()
        {
            building = true;
            var apps = AppList();
            for (int i = 0; i < 8; i++)
            {
                var cb = combos[i];
                var k = knobs[i];
                var items = new List<TargetItem>
                {
                    new TargetItem { Key = "", Name = "", Display = "— Gak dipakai —" },
                    new TargetItem { Key = "#master", Name = "Volume utama Windows", Display = "Volume utama Windows" },
                    new TargetItem { Key = "#soundboard", Name = "Volume soundboard", Display = "Volume soundboard (halaman web)" },
                    new TargetItem { Key = "#system", Name = "Suara sistem Windows", Display = "Suara sistem Windows" }
                };
                foreach (var s in apps) items.Add(new TargetItem { Key = s.Key, Name = s.Label, Display = s.Label });
                if (k.Target != "" && !items.Any(t => t.Key == k.Target))
                {
                    string nm = k.Label != "" ? k.Label : k.Target;
                    items.Add(new TargetItem { Key = k.Target, Name = nm, Display = nm + NotRunning });
                }
                cb.BeginUpdate();
                cb.Items.Clear();
                cb.Items.AddRange(items.ToArray());
                int idx = items.FindIndex(t => t.Key == k.Target);
                cb.SelectedIndex = idx < 0 ? 0 : idx;
                cb.EndUpdate();
            }
            building = false;
            PushState();
        }

        void OnTargetPicked(int n)
        {
            if (building) return;
            var t = combos[n].SelectedItem as TargetItem;
            if (t == null) return;
            knobs[n].Target = t.Key;
            knobs[n].Label = t.Name;
            SaveSettings();
            UpdateLevels();
            PushState();
        }

        string TargetName(Knob k)
        {
            if (k.Target == "#master") return "Volume utama Windows";
            if (k.Target == "#system") return "Suara sistem Windows";
            if (k.Target == "#soundboard") return "Volume soundboard";
            return k.Label != "" ? k.Label : k.Target;
        }

        // ---------- baca & ubah volume ----------
        bool TryGetVolume(string key, out float v)
        {
            v = 0;
            if (key == "#soundboard")
            {
                if (sbVolume < 0 || bridge == null || !bridge.AnyAuthed) return false;
                v = sbVolume;
                return true;
            }
            try
            {
                if (key == "#master")
                {
                    if (master == null) return false;
                    try { master.GetMasterVolumeLevelScalar(out v); }
                    catch { AudioApi.Rel(master); master = null; return false; }   // speaker-nya ilang: ambil yang baru nanti
                    return true;
                }
                foreach (var s in sessions)
                    if (s.Key == key) { s.Vol.GetMasterVolume(out v); return true; }
            }
            catch { }
            return false;
        }

        bool SetVolume(string key, float v)
        {
            v = Math.Max(0f, Math.Min(1f, v));
            Guid ctx = AudioApi.EventCtx;
            if (key == "#soundboard")
            {
                // Volume soundboard diatur sama halamannya sendiri: kirim angkanya ke sana.
                if (bridge == null || !bridge.AnyAuthed) return false;
                sbVolume = v;
                bridge.Broadcast(new Dictionary<string, object> { { "t", "sbVolume" }, { "v", Math.Round(v, 3) } });
                return true;
            }
            if (key == "#master")
            {
                try
                {
                    if (master == null) master = AudioApi.GetMasterEndpoint();
                    master.SetMasterVolumeLevelScalar(v, ref ctx);
                    return true;
                }
                catch { AudioApi.Rel(master); master = null; return false; }
            }
            bool any = false, broken = false;
            foreach (var s in sessions)
                if (s.Key == key) { try { s.Vol.SetMasterVolume(v, ref ctx); any = true; } catch { broken = true; } }
            if (!any || broken)
            {
                // Aplikasinya baru dibuka / sesinya ganti: baca ulang daftar, terus coba lagi.
                RefreshThrottled();
                foreach (var s in sessions)
                    if (s.Key == key) { try { s.Vol.SetMasterVolume(v, ref ctx); any = true; } catch { } }
            }
            return any;
        }

        double LevelOf(Knob k)
        {
            float v;
            return k.Target != "" && TryGetVolume(k.Target, out v) ? Math.Round(v, 3) : -1;
        }

        // Update bar volume di jendela, terus kirim angkanya ke soundboard.
        void UpdateLevels()
        {
            var levels = new double[8];
            for (int i = 0; i < 8; i++)
            {
                levels[i] = LevelOf(knobs[i]);
                if (levels[i] >= 0) { bars[i].Level = (float)levels[i]; pcts[i].Text = Gfx.Pct((float)levels[i]); }
                else { bars[i].Level = -1; pcts[i].Text = knobs[i].Target == "" ? "" : "—"; }
            }
            if (bridge != null && bridge.AnyAuthed)
                bridge.Broadcast(new Dictionary<string, object> { { "t", "levels" }, { "levels", levels } });
        }

        // ---------- ngobrol sama soundboard ----------
        void UpdateStatus()
        {
            string sb = bridgeError != null ? "jembatan gagal jalan (" + bridgeError + ")"
                      : bridge != null && bridge.AnyAuthed ? "nyambung"
                      : waiting.Count > 0 ? "nunggu izin" : "belum nyambung";
            statusLbl.Text = midiText + "   ·   Soundboard: " + sb;
            statusLbl.ForeColor = openNames.Length > 0 && bridgeError == null ? Muted : Accent;
            tips.SetToolTip(statusLbl, statusLbl.Text);
            if (tray != null)
            {
                bool linked = bridge != null && bridge.AnyAuthed;
                tray.Icon = linked ? IconLinked : Icon;
                string tip = "Soundboard" + (InApp ? (openNames.Length > 0 ? " · siap" : " · controller belum nyambung") : " · " + sb);
                tray.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;   // Windows cuma nerima 63 huruf
            }
            PushState();
        }

        Dictionary<string, object> BuildState()
        {
            var knobList = new List<Dictionary<string, object>>();
            foreach (var k in knobs)
                knobList.Add(new Dictionary<string, object> {
                    { "cc", k.Cc }, { "ch", k.Ch }, { "rel", k.Relative }, { "target", k.Target }, { "label", k.Label }, { "level", LevelOf(k) } });
            var apps = AppList().Select(s => new Dictionary<string, object> { { "key", s.Key }, { "label", s.Label } }).ToList();
            return new Dictionary<string, object> {
                { "t", "state" }, { "midi", midiText }, { "midiOk", openNames.Length > 0 },
                { "ports", openNames.ToList() },
                { "knobs", knobList }, { "apps", apps }, { "wiz", wizIndex }, { "learn", learnIndex },
                { "last", lastLbl.Text }, { "saveError", Store.LastError },
                { "autostart", AutoStart.IsOn() }, { "autostartError", autoError },
                { "buttons", buttons.Select((b, i) => new Dictionary<string, object> {
                    { "name", BtnNames[i] }, { "cc", b.Cc }, { "ch", b.Ch }, { "action", b.Action } }).ToList() },
                { "btnLearn", btnLearn },
                { "upd", new Dictionary<string, object> {
                    { "ok", updRoot != null }, { "avail", updAvail },
                    { "when", updSrc > 0 ? new DateTime(updSrc, DateTimeKind.Utc).ToLocalTime()
                        .ToString("d MMM yyyy, HH:mm", new System.Globalization.CultureInfo("id-ID")) : "" },
                    { "ver", Updater.InstalledVersion() }, { "gh", ghMode }, { "ghAvail", ghMode && ghAvail },
                    { "ghLatest", ghLatest }, { "ghChecking", ghChecking }, { "ghErr", ghError ?? "" } } } };
        }

        void PushState()
        {
            if (bridge != null && bridge.AnyAuthed) bridge.Broadcast(BuildState());
        }

        void OnBridgeMessage(BridgeClient c, Dictionary<string, object> m)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => OnBridgeMessage(c, m))); return; }
            string t = Bridge.Str(m, "t");
            if (t == "hello") { c.IsApp = Bridge.Str(m, "app") == "True"; HandleHello(c, Bridge.Str(m, "token")); return; }
            if (!c.Authed) return;   // belum diizinin: abaikan semua perintah
            int n = Bridge.Int(m, "n");
            bool validN = n >= 0 && n < 8;
            switch (t)
            {
                case "setTarget":
                    if (!validN) return;
                    knobs[n].Target = Bridge.Str(m, "key");
                    knobs[n].Label = Bridge.Str(m, "label");
                    SaveSettings();
                    RebuildCombos();
                    UpdateLevels();
                    break;
                case "wizard": ToggleWizard(); break;
                case "learn": if (validN) ToggleLearn(n); break;
                case "mode": if (validN) ToggleMode(n); break;
                case "cancel": wizIndex = -1; learnIndex = -1; btnLearn = -1; UpdateWizardUi(); break;
                case "btnAction":
                    {
                        string act = Bridge.Str(m, "action");
                        if (n >= 0 && n < buttons.Length && MediaButton.Actions.Contains(act))
                        {
                            buttons[n].Action = act;
                            SaveSettings();
                            PushState();
                        }
                        break;
                    }
                case "btnLearn":
                    if (n >= 0 && n < buttons.Length)
                    {
                        btnLearn = btnLearn == n ? -1 : n;
                        wizIndex = -1;
                        learnIndex = -1;
                        UpdateWizardUi();
                    }
                    break;
                case "refresh": OpenMidi(true); RefreshSessions(true); UpdateLevels(); break;
                case "setVolume":
                    {
                        float v = Bridge.Flt(m, "v");
                        if (validN && v >= 0 && knobs[n].Target != "") { SetVolume(knobs[n].Target, v); UpdateLevels(); }
                        break;
                    }
                case "soundboard":
                    {
                        float v = Bridge.Flt(m, "v");
                        if (v >= 0) { sbVolume = Math.Min(1f, v); UpdateLevels(); }
                        break;
                    }
                case "getState": bridge.Send(c, BuildState()); break;
                // Tab Chrome lama gak dioperin pad lagi kalau soundboard udah kebuka di dalam aplikasi.
                case "midiSub": c.WantMidi = Bridge.Str(m, "on") == "True" && (c.IsApp || !InApp); break;
                case "autostart":
                    {
                        object on;
                        if (m.TryGetValue("on", out on) && on is bool) SetAutoStart((bool)on);
                        break;
                    }
                case "update": if (c.IsApp) StartUpdate(); break;
                case "updCheck":
                    if (!CheckUpdate()) bridge.Send(c, BuildState()); else PushState();
                    MaybeCheckGitHub(true);
                    break;
            }
        }

        // ---------- update aplikasi ----------
        ToolStripMenuItem updateItem;
        string updRoot;          // folder project (null = belum dipasang lewat pasang.cmd versi baru / foldernya ilang)
        bool updAvail;           // ada kode baru yang belum kepasang
        long updSrc;             // kapan kodenya terakhir diubah (UTC ticks)
        int updTick;
        DateTime updStarted = DateTime.MinValue;
        // GitHub updates: on for any install whose source folder is not a git checkout (see Updater.IsDevFolder).
        bool ghMode;
        bool ghAvail;            // GitHub has a newer VERSION than the installed one
        bool ghChecking;
        string ghLatest = "";    // last VERSION read from GitHub
        string ghError;          // last check failed (offline etc.)
        string ghNotified;       // version already announced with a popup this session
        DateTime ghLastCheck = DateTime.MinValue;
        readonly DateTime appStarted = DateTime.UtcNow;

        // Balikin true kalau statusnya berubah (biar halaman soundboard dikabarin).
        bool CheckUpdate()
        {
            string root = null;
            long src = 0;
            bool avail = false;
            try
            {
                root = Updater.Root();
                if (root != null) { src = Updater.SourceStamp(root); avail = src > Updater.InstalledStamp(); }
            }
            catch { }
            bool gh = !Updater.IsDevFolder(root);
            bool changed = root != updRoot || avail != updAvail || src != updSrc || gh != ghMode;
            updRoot = root; updAvail = avail; updSrc = src; ghMode = gh;
            UpdateMenuText();
            return changed;
        }

        void UpdateMenuText()
        {
            if (updateItem != null)
                updateItem.Text = updAvail || (ghMode && ghAvail) ? "Update aplikasi (ada versi baru)" : "Update aplikasi";
        }

        // Check GitHub for a newer version: 1 minute after start, then every 6 hours (soon = the user is looking
        // at the update card / tray menu: at most every 10 minutes). Never runs for a dev folder.
        async void MaybeCheckGitHub(bool soon)
        {
            if (!ghMode || ghChecking) return;
            var now = DateTime.UtcNow;
            if (soon ? now - ghLastCheck < TimeSpan.FromMinutes(10)
                     : now - appStarted < TimeSpan.FromMinutes(1) || now - ghLastCheck < TimeSpan.FromHours(6)) return;
            ghChecking = true;
            ghLastCheck = now;
            PushState();
            string latest = null, err = null;
            try { latest = await Updater.LatestVersionAsync(); }
            catch (Exception ex) { err = ex.Message; }
            ghChecking = false;
            if (IsDisposed) return;
            if (latest != null && !Updater.ValidVersion(latest)) { err = "Nomor versi di GitHub gak kebaca."; latest = null; }
            if (latest != null)
            {
                ghLatest = latest;
                ghAvail = Updater.Newer(latest, Updater.InstalledVersion());
                ghError = null;
            }
            else
            {
                ghError = err;
                ghLastCheck = now - TimeSpan.FromHours(6) + TimeSpan.FromMinutes(30);   // offline: try again in 30 minutes
            }
            UpdateMenuText();
            if (ghAvail && ghNotified != ghLatest)
            {
                ghNotified = ghLatest;
                osd.ShowInfo("Ada versi baru Soundboard", "Versi " + ghLatest + " udah ada di GitHub. Buka ⚙ Setelan → Update aplikasi.");
            }
            PushState();
        }

        void StartUpdate()
        {
            CheckUpdate();
            // GitHub install: download the latest version. Local source edited since the last install: install that instead.
            bool viaGitHub = ghMode && !updAvail;
            if (!viaGitHub && updRoot == null)
            {
                osd.ShowInfo("Update aplikasi", "Folder project-nya gak ketemu. Pasang sekali lewat pasang.cmd dulu.");
                return;
            }
            if (DateTime.UtcNow - updStarted < TimeSpan.FromSeconds(30)) return;   // kepencet dobel
            updStarted = DateTime.UtcNow;
            try
            {
                if (viaGitHub)
                {
                    Updater.StartGitHub();
                    osd.ShowInfo("Update aplikasi", "Lagi download versi terbaru dari GitHub… Soundboard ketutup bentar terus kebuka lagi.");
                }
                else
                {
                    Updater.Start(updRoot);
                    osd.ShowInfo("Update aplikasi", "Lagi masang versi terbaru… Soundboard ketutup bentar terus kebuka lagi.");
                }
            }
            catch (Exception ex)
            {
                updStarted = DateTime.MinValue;
                osd.ShowInfo("Update gagal", ex.Message);
                Program.LogError(ex);
            }
        }

        void Deny(BridgeClient c)
        {
            c.Denied = true;
            waiting.Remove(c);
            bridge.Send(c, new Dictionary<string, object> { { "t", "auth" }, { "ok", false } });
            AbortLater(c);   // jangan biarin sambungan yang ditolak nempatin slot terus
        }

        static async void AbortLater(BridgeClient c)
        {
            await Task.Delay(1000);   // kasih waktu pesan "ditolak"-nya nyampe dulu
            try { c.Ws.Abort(); } catch { }
        }

        void HandleHello(BridgeClient c, string token)
        {
            c.SaidHello = true;
            if (c.Authed) return;
            if (!string.IsNullOrEmpty(Store.Token) && token == Store.Token) { Authorize(c); return; }
            // Udah pernah ditolak, baru aja ada yang ditolak, atau kebanyakan yang ngantre: tolak tanpa nanya.
            if (c.Denied || DateTime.UtcNow < pairBlockUntil || (!waiting.Contains(c) && waiting.Count >= 3)) { Deny(c); return; }
            if (!waiting.Contains(c)) waiting.Add(c);
            bridge.Send(c, new Dictionary<string, object> { { "t", "auth" }, { "ok", false }, { "pending", true } });
            UpdateStatus();
            if (pairingPrompt) return;
            pairingPrompt = true;
            BeginInvoke(new Action(AskPairing));   // dialognya jangan nahan pesan yang lagi diproses
        }

        void AskPairing()
        {
            try { AskPairingNow(); }
            catch (Exception ex) { Program.LogError(ex); pairingPrompt = false; }
        }

        void AskPairingNow()
        {
            // Yang ikut diizinin cuma sambungan yang udah nunggu SEBELUM dialog muncul.
            var asked = waiting.Where(x => x.Ws.State == WebSocketState.Open).ToArray();
            if (asked.Length == 0) { waiting.Clear(); pairingPrompt = false; UpdateStatus(); return; }
            DialogResult r;
            using (var owner = new Form { TopMost = true, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None,
                                          StartPosition = FormStartPosition.CenterScreen, Size = new Size(1, 1), Opacity = 0 })
            {
                owner.Show();
                owner.Activate();
                r = MessageBox.Show(owner,
                    "Halaman soundboard di browser minta nyambung ke Knob Mixer, biar knob bisa diatur dari soundboard.\n\n"
                    + "Klik Yes cuma kalau lu barusan buka atau refresh soundboard. Kalau lu gak lagi buka soundboard, klik No.\n\n"
                    + "Cukup sekali, habis itu gak ditanya lagi.",
                    "Knob Mixer", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            }
            bool ok = r == DialogResult.Yes;
            if (ok && string.IsNullOrEmpty(Store.Token)) { Store.Token = NewToken(); SaveSettings(); }
            foreach (var c in asked)
            {
                waiting.Remove(c);
                if (c.Ws.State != WebSocketState.Open) continue;
                if (ok) Authorize(c); else Deny(c);
            }
            // Abis klik "No": jangan nanya lagi sebentar. Kalau ditolak berulang kali (misal ada halaman aneh yang
            // nyoba nyambung terus), jedanya makin lama: 1 menit → 5 menit → 30 menit.
            if (ok) pairDenials = 0;
            else pairBlockUntil = DateTime.UtcNow.AddSeconds(pairDenials == 0 ? 60 : pairDenials == 1 ? 300 : 1800);
            if (!ok) pairDenials++;
            pairingPrompt = false;
            // Yang dateng pas dialog kebuka: ditanya terpisah (kalau tadi Yes), atau ikut ditolak (kalau tadi No).
            waiting.RemoveAll(x => x.Ws.State != WebSocketState.Open);
            if (waiting.Count > 0)
            {
                if (ok) { pairingPrompt = true; BeginInvoke(new Action(AskPairing)); }
                else foreach (var c in waiting.ToArray()) Deny(c);
            }
            UpdateStatus();
        }

        void Authorize(BridgeClient c)
        {
            c.Authed = true;
            waiting.Remove(c);
            bridge.Send(c, new Dictionary<string, object> { { "t", "auth" }, { "ok", true }, { "token", Store.Token } });
            bridge.Send(c, BuildState());
            if (!c.IsApp && InApp) bridge.Send(c, new Dictionary<string, object> { { "t", "moved" } });
            UpdateStatus();
        }

        static string NewToken()
        {
            var b = new byte[16];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }

        // ---------- MIDI ----------
        // Buka ulang semua jalur MIDI (dikerjain thread MIDI, hasilnya nyusul lewat ApplyMidi).
        // bleToo = port Bluetooth ikut dibuka ulang (tombol "Cari ulang", abis sleep).
        void OpenMidi() { OpenMidi(false); }
        void OpenMidi(bool bleToo) { RequestMidi(bleToo ? 2 | 16 : 2); }

        void OnMidiRaw(MidiInput dev, int packed)
        {
            long ts = Stopwatch.GetTimestamp();
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(new Action(() => OnMidi(dev, packed, ts))); } catch { }
        }

        void OnMidi(MidiInput dev, int packed, long ts)
        {
            if (dev.Closed) return;   // pesan dari jalur yang udah ditutup, telat nyampe: abaikan
            int st = packed & 0xFF, d1 = (packed >> 8) & 0x7F, d2 = (packed >> 16) & 0x7F;
            if (st < 0x80 || st >= 0xF0) return;
            // Pad (note on/off) dioper ke soundboard apa adanya, dari tiap jalur, sebelum saringan dobel di bawah:
            // soundboard punya saringan sendiri per jalur (pencet & lepas harus dari jalur yang sama).
            if ((st & 0xE0) == 0x80) ForwardNote(dev, st, d1, d2);
            if ((st & 0xF0) != 0xB0) return;           // cuma knob (CC) yang dipakai di sini
            int ch = (st & 0x0F) + 1;
            string key = ch + ":" + d1;
            // Alat yang nyambung lewat USB + Bluetooth ngirim sinyal yang sama lewat beberapa jalur, dan yang lewat
            // Bluetooth bisa telat ratusan milidetik. Tiap CC dipegang satu jalur, yang lain diabaikan selama 1,5 detik.
            // Tanpa ini, satu pencetan Play/Pause bisa kebaca dua kali (jadi gak ngapa-ngapain).
            // This is the only duplicate filter for CCs, and it must stay that way. The SMC-PAD sends every knob
            // message on two USB ports (SMC-PAD + MIDIIN2) 0.2 ms apart, from two driver threads, so either copy can
            // arrive first. An extra "same message from another port" filter used to drop the owner's copy whenever
            // the other port's copy came first: both copies were lost and the volume jumped by 2-4 steps.
            KeyValuePair<MidiInput, long> own;
            if (ccOwner.TryGetValue(key, out own) && own.Key != dev && ts - own.Value < Stopwatch.Frequency * 3 / 2) return;
            ccOwner[key] = new KeyValuePair<MidiInput, long>(dev, ts);
            lastLbl.Text = "Sinyal terakhir: CC " + d1 + " · nilai " + d2 + " · ch " + ch + " · " + dev.Name;

            // Lagi masang tombol: sinyal pertama yang "ditekan" jadi tombolnya.
            if (btnLearn >= 0)
            {
                if (d2 > 0) { AssignButton(btnLearn, ch, d1); btnLearn = -1; UpdateWizardUi(); }
                return;
            }
            // Lagi masang satu knob: knob yang diputer jadi knob baris itu.
            if (learnIndex >= 0)
            {
                int n = learnIndex;
                learnIndex = -1;
                Assign(n, ch, d1, ts);
                UpdateWizardUi();
                return;
            }
            // Tombol di alat dipencet. Fungsinya jalan sekali pas baru ditekan (127), bukan pas dilepas (0)
            // atau kalau alat ngirim "ditekan" berulang selama ditahan.
            for (int b = 0; b < buttons.Length; b++)
                if (buttons[b].Cc == d1 && buttons[b].Ch == ch)
                {
                    if (d2 > 0 && !buttons[b].Down) DoButton(b);
                    buttons[b].Down = d2 > 0;
                    return;
                }

            if (wizIndex >= 0)
            {
                if (wizUsed.Contains(key)) { FeedOnly(ch, d1, d2); return; }   // knob yang barusan dipasang masih diputer
                wizUsed.Add(key);
                Assign(wizIndex, ch, d1, ts);
                wizIndex++;
                if (wizIndex >= 8)
                {
                    wizIndex = -1;
                    osd.ShowInfo("Mapping knob beres", "Sekarang pilih tiap knob mau ngatur aplikasi apa.");
                }
                UpdateWizardUi();
                return;
            }
            for (int n = 0; n < 8; n++)
                if (knobs[n].Cc == d1 && knobs[n].Ch == ch) ApplyKnob(n, d2, ts);
        }

        void ForwardNote(MidiInput dev, int st, int d1, int d2)
        {
            if (bridge == null) return;
            Dictionary<string, object> msg = null;
            foreach (var c in bridge.Clients.ToArray())
            {
                if (!c.Authed || !c.WantMidi) continue;
                if (msg == null)
                    msg = new Dictionary<string, object> {
                        { "t", "midi" }, { "p", dev.Name }, { "i", dev.Id + ":" + dev.Name }, { "d", new[] { st, d1, d2 } } };
                bridge.Send(c, msg);
            }
        }

        void FeedOnly(int ch, int cc, int val)
        {
            for (int n = 0; n < 8; n++)
                if (knobs[n].Cc == cc && knobs[n].Ch == ch && knobs[n].Feed(val)) { SaveSettings(); UpdateCcLabels(); }
        }

        void Assign(int n, int ch, int cc, long ts)
        {
            for (int i = 0; i < 8; i++)
                if (i != n && knobs[i].Cc == cc && knobs[i].Ch == ch) { knobs[i].Cc = -1; knobs[i].Ch = -1; }
            foreach (var b in buttons)   // CC yang jadi knob gak boleh sekalian jadi tombol
                if (b.Cc == cc && b.Ch == ch) { b.Cc = -1; b.Ch = -1; }
            var k = knobs[n];
            k.Cc = cc; k.Ch = ch;
            k.Relative = false; k.Locked = false;
            k.ResetDetect();
            k.GraceUntil = ts + (long)(Stopwatch.Frequency * 1.2);
            SaveSettings();
            UpdateCcLabels();
        }

        void ApplyKnob(int n, int raw, long ts)
        {
            var k = knobs[n];
            if (k.Feed(raw)) { SaveSettings(); UpdateCcLabels(); }
            if (ts < k.GraceUntil) return;
            string title = "KNOB " + (n + 1) + " · " + TargetName(k);
            if (k.Target == "") { osd.ShowInfo("KNOB " + (n + 1), "Belum dipasang ke aplikasi. Pilih di jendela Knob Mixer."); return; }

            float v;
            if (k.Relative)
            {
                float cur;
                if (!TryGetVolume(k.Target, out cur)) { RefreshThrottled(); if (!TryGetVolume(k.Target, out cur)) { NotRunningInfo(title, k.Target); return; } }
                // Knob endless: 1..63 = naik, 65..127 = turun, atau 64±n. Langkahnya dibatasi biar gak loncat.
                int d = k.RelStep(raw);
                v = cur + d * 0.02f;
            }
            else v = raw / 127f;
            v = Math.Max(0f, Math.Min(1f, v));

            if (SetVolume(k.Target, v))
            {
                osd.ShowValue(title, v);
                UpdateLevels();
            }
            else NotRunningInfo(title, k.Target);
        }

        void NotRunningInfo(string title, string target)
        {
            osd.ShowInfo(title, target == "#soundboard"
                ? "Soundboard belum kebuka, atau belum nyambung ke Knob Mixer."
                : "Aplikasinya lagi gak kebuka, atau belum pernah ngeluarin suara.");
        }

        // ---------- mapping knob ----------
        // ---------- tombol di alat ----------
        void AssignButton(int n, int ch, int cc)
        {
            for (int i = 0; i < buttons.Length; i++)
                if (i != n && buttons[i].Cc == cc && buttons[i].Ch == ch) { buttons[i].Cc = -1; buttons[i].Ch = -1; }
            for (int i = 0; i < knobs.Length; i++)   // CC yang dipakai tombol gak boleh sekalian jadi knob
                if (knobs[i].Cc == cc && knobs[i].Ch == ch) { knobs[i].Cc = -1; knobs[i].Ch = -1; }
            buttons[n].Cc = cc;
            buttons[n].Ch = ch;
            SaveSettings();
            UpdateCcLabels();
            osd.ShowInfo("Tombol " + BtnNames[n], "Kepasang ke CC " + cc + ".");
        }

        void DoButton(int b)
        {
            string a = buttons[b].Action, title = "Tombol " + BtnNames[b];
            if (a == "") { osd.ShowInfo(title, "Belum dikasih fungsi. Atur di kotak Knob di soundboard."); return; }
            if (a == "sbstop")
            {
                if (bridge == null || !bridge.AnyAuthed) { osd.ShowInfo(title, "Soundboard belum nyambung ke Knob Mixer."); return; }
                bridge.Broadcast(new Dictionary<string, object> { { "t", "sbStopAll" } });
                osd.ShowInfo(title, MediaButton.Label(a));
                return;
            }
            // Tombol media Windows: dipencet "beneran" kayak tombol di keyboard multimedia.
            byte vk = a == "playpause" ? (byte)0xB3 : a == "stop" ? (byte)0xB2 : a == "next" ? (byte)0xB0 : a == "prev" ? (byte)0xB1 : (byte)0;
            if (vk == 0) return;
            keybd_event(vk, 0, 0x1 /* EXTENDEDKEY */, UIntPtr.Zero);
            keybd_event(vk, 0, 0x1 | 0x2 /* KEYUP */, UIntPtr.Zero);
            osd.ShowInfo(title, MediaButton.Label(a));
        }

        void ToggleWizard()
        {
            if (wizIndex >= 0) wizIndex = -1;
            else { learnIndex = -1; wizIndex = 0; wizUsed.Clear(); }
            UpdateWizardUi();
        }

        void ToggleLearn(int n)
        {
            if (learnIndex == n) learnIndex = -1;
            else { wizIndex = -1; learnIndex = n; }
            UpdateWizardUi();
        }

        void ToggleMode(int n)
        {
            var k = knobs[n];
            if (k.Cc < 0) return;
            k.Relative = !k.Relative;
            k.Locked = true;
            SaveSettings();
            UpdateCcLabels();
        }

        void UpdateWizardUi()
        {
            for (int i = 0; i < 8; i++)
            {
                rows[i].BackColor = (i == wizIndex || i == learnIndex) ? RowActive : RowBg;
                learnBtns[i].Text = i == learnIndex ? "Batal" : "Pasang";
            }
            wizBtn.Text = wizIndex >= 0 ? "Batal mapping" : "Mapping knob 1–8";
            if (wizIndex >= 0)
            {
                hintLbl.ForeColor = Accent;
                hintLbl.Text = "Puter KNOB " + (wizIndex + 1) + " di alat (" + (wizIndex + 1) + "/8). Diputer dikit aja udah cukup. Esc = batal.";
            }
            else if (learnIndex >= 0)
            {
                hintLbl.ForeColor = Accent;
                hintLbl.Text = "Puter knob yang mau dipasang ke baris " + (learnIndex + 1) + "…   Esc = batal.";
            }
            else if (btnLearn >= 0)
            {
                hintLbl.ForeColor = Accent;
                hintLbl.Text = "Pencet tombol di alat yang mau dipasang ke " + BtnNames[btnLearn] + "…   Esc = batal.";
            }
            else if (Store.LastError != null)
            {
                hintLbl.ForeColor = Accent;
                hintLbl.Text = "Setelan GAGAL disimpen, jadi bakal ilang pas program ditutup. Alasan: " + Store.LastError;
            }
            else
            {
                hintLbl.ForeColor = Muted;
                hintLbl.Text = DefaultHint;
            }
            tips.SetToolTip(hintLbl, Store.SavedTo != null ? "Setelan disimpen di: " + Store.SavedTo : "");
            PushState();
        }

        void SaveSettings()
        {
            bool ok = Store.Save(knobs, buttons);
            if (!ok || hintLbl.Text.StartsWith("Setelan GAGAL")) UpdateWizardUi();
        }

        void UpdateCcLabels()
        {
            for (int i = 0; i < 8; i++)
            {
                var k = knobs[i];
                ccLabels[i].Text = k.Cc < 0 ? "belum" : "CC " + k.Cc + " " + (k.Relative ? "rel" : "abs");
            }
            PushState();
        }

        void SetAutoStart(bool on)
        {
            autoError = AutoStart.Set(on);
            if (autoChk != null) autoChk.Checked = AutoStart.IsOn();
            if (autoError != null) osd.ShowInfo("Nyala otomatis gagal diubah", autoError);
            else osd.ShowInfo("Knob Mixer", on ? "Bakal nyala otomatis tiap Windows nyala." : "Gak nyala otomatis lagi pas Windows nyala.");
            PushState();
        }

        // ---------- jendela & tray ----------
        public void ExitForReal() { reallyExit = true; Close(); }

        void ShowMain()
        {
            allowShow = true;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            UpdateLevels();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && closeClicked)
            {
                e.Cancel = true;
                Hide();
                if (!balloonShown)
                {
                    balloonShown = true;
                    tray.ShowBalloonTip(4000, "Knob Mixer masih jalan",
                        "Knob tetap bisa dipakai. Ikonnya di pojok kanan bawah, klik kanan → Keluar buat nutup beneran.", ToolTipIcon.Info);
                }
                return;
            }
            base.OnFormClosing(e);
        }

        // Beres-beres pas beneran ketutup. Sengaja bukan di FormClosing: itu juga kepanggil pas Windows baru
        // nanya "boleh shutdown?". Kalau shutdown-nya dibatalin (misal ada app lain yang nahan), program ini
        // dulu udah keburu mati setengah (MIDI, tray, soundboard ketutup) padahal masih jalan.
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            refreshTimer.Stop();
            uiTimer.Stop();
            if (bridge != null) bridge.Stop();
            // Tutup semua jalur MIDI di thread MIDI. Kalau thread itu lagi nyangkut, jangan ditungguin lama.
            RequestMidi(4);
            if (midiThread != null) midiThread.Join(1500);
            if (sbWin != null) sbWin.CloseForReal();
            tray.Visible = false;
            base.OnFormClosed(e);
        }
    }

    // ======================= Jendela Soundboard =======================
    // Halaman soundboard (soundboard.html di sebelah exe) dibuka di dalam aplikasi pakai WebView2 (mesin Edge
    // bawaan Windows), jadi gak butuh Chrome lagi. Jendelanya boleh ditutup / disembunyiin: halamannya tetap jalan
    // di belakang, jadi pad tetap bunyi.
    class SoundboardForm : Form
    {
        Microsoft.Web.WebView2.WinForms.WebView2 web;
        public bool Ready;              // halaman soundboard lagi kebuka & jalan di sini
        public string Error;            // kenapa terakhir gagal kebuka (null = aman)
        public Action OnReady;          // dipanggil tiap halamannya (ulang) kebuka
        public Action OnFirstHide;      // pertama kali jendelanya ditutup (kasih tau masih jalan di tray)
        bool reallyClose, hiddenOnce, devTools;
        string token;
        int gen;                        // naik tiap mesinnya dibikin ulang: kabar dari mesin yang lama diabaikan
        int quickRestarts, failures;    // bikin ulang langsung (maks 3x per 10 menit) / gagal kebuka berturut-turut
        DateTime quickWindow = DateTime.MinValue;
        System.Windows.Forms.Timer retryTimer;
        static readonly Color Dark = Color.FromArgb(14, 14, 18);

        public SoundboardForm(Icon icon)
        {
            Text = "Soundboard";
            Icon = icon;
            BackColor = Dark;
            StartPosition = FormStartPosition.Manual;
            Bounds = Centered(new Size(0, 0));
            MinimumSize = new Size(520, 480);
            ShowInTaskbar = true;
            MakeWebView();
        }

        // Posisi di tengah layar utama. size kosong = ukuran awal (¾ lebar, ⅞ tinggi layar).
        static Rectangle Centered(Size size)
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            int w = size.Width > 0 ? Math.Min(size.Width, wa.Width) : Math.Min(wa.Width - 60, Math.Max(900, wa.Width * 3 / 4));
            int h = size.Height > 0 ? Math.Min(size.Height, wa.Height) : Math.Min(wa.Height - 40, Math.Max(700, wa.Height * 7 / 8));
            return new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2, w, h);
        }

        void MakeWebView()
        {
            web = new Microsoft.Web.WebView2.WinForms.WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Dark };
            Controls.Add(web);
        }

        // The WebView2 control only hears when the window is shown, not when it's hidden (tested): the window
        // tells the page itself, both ways, once the control is done with its own update.
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(KeepPageAwake)); } catch { }   // closing down
        }

        // Long pads play from their file through <audio> elements, and the browser neither loads nor plays media in a
        // page that is hidden and has never played any. The window sits in the tray from login, so long pads stayed
        // silent until it was opened once (tested). So a freshly loaded page counts as "visible" to the browser until
        // it reports it has played a silent clip ("sb:media-ready", mediaReady); after that it follows the window
        // like any page (forcing "visible" all the time kept the hidden page drawn, at ~140 MB of GPU memory).
        // The page is also told the real state (window.__sbHidden) and skips drawing while nobody can see it.
        static readonly System.Reflection.FieldInfo ControllerField = typeof(Microsoft.Web.WebView2.WinForms.WebView2)
            .GetField("_coreWebView2Controller", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        static bool controllerMissingLogged;
        FormWindowState lastWindowState;
        bool mediaReady;                // the page has played media once (see above)

        void KeepPageAwake()
        {
            try
            {
                if (web == null || web.IsDisposed || web.CoreWebView2 == null) return;
                bool hidden = !Visible || WindowState == FormWindowState.Minimized;
                var c = ControllerField == null ? null : ControllerField.GetValue(web) as Microsoft.Web.WebView2.Core.CoreWebView2Controller;
                if (c == null)
                {
                    if (!controllerMissingLogged) { controllerMissingLogged = true; Program.LogError(new Exception("WebView2 controller not found: long pads may stay silent while the window is hidden")); }
                }
                else
                {
                    bool want = !mediaReady || !hidden;
                    if (c.IsVisible != want) c.IsVisible = want;
                    // While it's "visible" only for the silent clip (window hidden), it's 1x1 px: drawing the whole page
                    // for nobody set up ~120 MB of GPU memory (measured: 90 MB like this, 190 MB at full size).
                    var b = !mediaReady && hidden ? new Rectangle(0, 0, 1, 1) : web.ClientRectangle;
                    if (c.Bounds != b) c.Bounds = b;
                }
                web.CoreWebView2.ExecuteScriptAsync("window.__sbHidden=" + (hidden ? "true" : "false") + ";dispatchEvent(new Event('sbvisibility'))");
            }
            catch (Exception ex) { Program.LogError(ex); }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState != lastWindowState) { lastWindowState = WindowState; KeepPageAwake(); }   // minimized / restored
        }

        static string JsString(string s)
        {
            return new JavaScriptSerializer().Serialize(s ?? "");
        }

        public void Start(string token, bool devTools)
        {
            this.token = token;
            this.devTools = devTools;
            Init(++gen);
        }

        async void Init(int my)
        {
            try
            {
                string html = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "soundboard.html");
                if (!File.Exists(html)) { Fail("soundboard.html gak ada di sebelah " + Path.GetFileName(Application.ExecutablePath)); return; }
                string data = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KnobMixer"), "WebView2");
                Directory.CreateDirectory(data);
                // Suara boleh bunyi tanpa klik halaman dulu, dan halaman gak diperlambat pas jendelanya ketutup / di belakang.
                var opts = new Microsoft.Web.WebView2.Core.CoreWebView2EnvironmentOptions(
                    "--autoplay-policy=no-user-gesture-required --disable-background-timer-throttling " +
                    "--disable-renderer-backgrounding --disable-backgrounding-occluded-windows");
                var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, data, opts);
                if (my != gen) return;
                var handle = web.Handle;   // jendelanya boleh belum pernah tampil, tapi kontrolnya butuh handle
                GC.KeepAlive(handle);
                await web.EnsureCoreWebView2Async(env);
                if (my != gen) return;
                var cw = web.CoreWebView2;
                cw.Settings.AreDefaultContextMenusEnabled = devTools;
                cw.Settings.AreDevToolsEnabled = devTools;
                cw.Settings.IsStatusBarEnabled = false;
                cw.Settings.IsZoomControlEnabled = false;
                mediaReady = false;
                KeepPageAwake();   // the window may never be shown (started at login): see KeepPageAwake
                cw.WebMessageReceived += (s, e) =>
                {
                    if (my != gen) return;
                    string m = null;
                    try { m = e.TryGetWebMessageAsString(); } catch { }
                    if (m == "sb:media-ready") { mediaReady = true; KeepPageAwake(); }
                };
                // A new page (reload, crash recovery) has played nothing yet: "visible" again until it has.
                cw.NavigationStarting += (s, e) => { if (my != gen) return; mediaReady = false; KeepPageAwake(); };
                // Izin yang dipakai halaman soundboard (nama speaker = izin mic, download backup, MIDI langsung,
                // penyimpanan permanen = suara & setelan gak boleh dibuang otomatis walau disk penuh).
                cw.PermissionRequested += (s, e) =>
                {
                    if (!e.Uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return;
                    var k = e.PermissionKind;
                    if (k == Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind.Microphone ||
                        k == Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind.Autoplay ||
                        k == Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind.MultipleAutomaticDownloads ||
                        k == Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind.MidiSystemExclusiveMessages ||
                        k == Microsoft.Web.WebView2.Core.CoreWebView2PermissionKind.PersistentStorage)
                        e.State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState.Allow;
                };
                // Link web (kalau ada) dibuka di browser biasa, jangan di jendela ini. Selain http/https gak dibuka.
                cw.NewWindowRequested += (s, e) =>
                {
                    e.Handled = true;
                    Uri u;
                    if (Uri.TryCreate(e.Uri, UriKind.Absolute, out u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
                        try { Process.Start(u.AbsoluteUri); } catch { }
                };
                // Halaman tau dia jalan di dalam aplikasi, dan langsung dapet kunci sambungan (gak perlu klik izin).
                // Kuncinya cuma dikasih ke halaman file lokal (soundboard.html), bukan ke halaman lain.
                await cw.AddScriptToExecuteOnDocumentCreatedAsync(
                    "if(location.protocol==='file:'){window.__soundboardApp=true;" +
                    "try{localStorage.setItem('knobmixer-token'," + JsString(token) + ")}catch(e){}}");
                if (my != gen) return;
                cw.NavigationCompleted += (s, e) =>
                {
                    if (my != gen) return;
                    if (!e.IsSuccess)
                    {
                        if (!Ready && e.WebErrorStatus != Microsoft.Web.WebView2.Core.CoreWebView2WebErrorStatus.OperationCanceled)
                            Fail("Halaman soundboard gagal kebuka (" + e.WebErrorStatus + ").");
                        return;
                    }
                    failures = 0;
                    Error = null;
                    KeepPageAwake();   // a freshly (re)loaded page needs to know whether the window is hidden
                    bool first = !Ready;
                    Ready = true;
                    var r = OnReady;
                    if (first && r != null) r();
                };
                // Halamannya crash / nge-hang (atau layanan audionya mati): muat ulang sendiri.
                // Mesinnya mati total: bikin ulang.
                cw.ProcessFailed += (s, e) =>
                {
                    if (my != gen) return;
                    string desc = "";
                    try { desc = e.ProcessDescription ?? ""; } catch { }
                    Program.LogError(new Exception("WebView2 ProcessFailed: " + e.ProcessFailedKind + (desc != "" ? " (" + desc + ")" : "")));
                    try
                    {
                        var k = e.ProcessFailedKind;
                        if (k == Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.RenderProcessExited ||
                            k == Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.RenderProcessUnresponsive ||
                            (k == Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.UtilityProcessExited &&
                             desc.IndexOf("audio", StringComparison.OrdinalIgnoreCase) >= 0))
                            cw.Reload();
                        else if (k == Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.BrowserProcessExited)
                        {
                            Ready = false;
                            BeginInvoke(new Action(() => Restart(my)));
                        }
                    }
                    catch { }
                };
                cw.Navigate(new Uri(html).AbsoluteUri);
            }
            catch (Exception ex)
            {
                if (my != gen) return;
                Program.LogError(ex);
                Fail(ex.Message);
            }
        }

        // Gagal kebuka: dicoba lagi sendiri (30 detik, 2 menit, terus tiap 10 menit).
        void Fail(string why)
        {
            Ready = false;
            Error = why;
            if (reallyClose || IsDisposed) return;
            int[] waits = { 30, 120, 600 };
            int sec = waits[Math.Min(failures, waits.Length - 1)];
            failures++;
            if (retryTimer == null)
            {
                retryTimer = new System.Windows.Forms.Timer();
                retryTimer.Tick += delegate { retryTimer.Stop(); if (!reallyClose && !IsDisposed) Recreate(); };
            }
            retryTimer.Stop();
            retryTimer.Interval = sec * 1000;
            retryTimer.Start();
        }

        // Mesinnya mati total: langsung bikin ulang (maks 3x per 10 menit). Lebih dari itu pakai jeda.
        void Restart(int my)
        {
            if (my != gen || reallyClose || IsDisposed) return;
            if (DateTime.UtcNow - quickWindow > TimeSpan.FromMinutes(10)) { quickWindow = DateTime.UtcNow; quickRestarts = 0; }
            if (quickRestarts++ < 3) Recreate();
            else Fail("Mesin WebView2-nya mati terus.");
        }

        void Recreate()
        {
            if (retryTimer != null) retryTimer.Stop();
            Ready = false;
            try { Controls.Remove(web); web.Dispose(); } catch { }
            MakeWebView();
            Init(++gen);
        }

        // Jendelanya mau dibuka tapi halamannya lagi gagal: langsung coba lagi, gak usah nunggu jadwal.
        public void RetryNow()
        {
            if (Error != null && !reallyClose && !IsDisposed) Recreate();
        }

        // Halamannya kebuka tapi gak nyambung ke Knob Mixer (macet di dalam, padahal gak crash): muat ulang.
        public void ReloadPage()
        {
            try { if (web != null && web.CoreWebView2 != null) web.CoreWebView2.Reload(); } catch { }
        }

        public void ShowFront()
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            // Monitornya dicabut / resolusinya ganti: jendela yang nyasar ke luar layar ditarik ke tengah lagi.
            if (WindowState == FormWindowState.Normal && !Screen.AllScreens.Any(sc =>
                {
                    var r = Rectangle.Intersect(sc.WorkingArea, Bounds);
                    return r.Width >= 120 && r.Height >= 60;
                }))
                Bounds = Centered(Size);
            Activate();
        }

        // Tombol X (atau ditutup dari luar) = sembunyi aja: halamannya tetap jalan di belakang, pad tetap bunyi.
        // Ketutup beneran cuma pas keluar lewat tray, atau Windows-nya mati.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyClose && e.CloseReason != CloseReason.WindowsShutDown)
            {
                e.Cancel = true;
                Hide();
                if (e.CloseReason == CloseReason.UserClosing && !hiddenOnce)
                {
                    hiddenOnce = true;
                    var f = OnFirstHide;
                    if (f != null) f();
                }
                return;
            }
            base.OnFormClosing(e);
        }

        public void CloseForReal()
        {
            reallyClose = true;
            if (retryTimer != null) retryTimer.Stop();
            try { Close(); } catch { }
            try { web.Dispose(); } catch { }
        }
    }

    static class Program
    {
        public const string ShowEventName = "KnobMixer-SMCPAD-7f3a-show";   // dipencet dari salinan kedua = munculin jendela
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int RegisterApplicationRestart(string args, int flags);
        public static EventWaitHandle ShowEvent;   // dipencet salinan kedua exe = munculin jendela soundboard

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--selftest") return SelfTest(args[1]);
            if (args.Length >= 2 && args[0] == "--snapshot") return Snapshot(args[1]);

            bool created;
            using (var mutex = new Mutex(true, "KnobMixer-SMCPAD-7f3a", out created))
            {
                if (!created)
                {
                    // Udah jalan: suruh yang lagi jalan munculin jendela Soundboard-nya, terus yang ini keluar.
                    try
                    {
                        using (var ev = EventWaitHandle.OpenExisting(ShowEventName))
                        {
                            // Yang diklik itu exe ini, jadi exe ini yang boleh "nyuruh maju ke depan". Izinnya dioper
                            // ke yang lagi jalan, biar jendelanya beneran muncul di depan (bukan cuma kedip di taskbar).
                            try { AllowSetForegroundWindow(-1); } catch { }
                            ev.Set();
                        }
                    }
                    catch { MessageBox.Show("Soundboard udah jalan. Klik dua kali ikonnya di pojok kanan bawah (tray).", "Soundboard"); }
                    return 0;
                }
                // Dibikin paling awal: exe yang diklik pas program ini baru nyala tetap kedengeran.
                try { ShowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName); } catch { }
                // Kalau program ini crash / nge-hang, Windows nyalain lagi sendiri (diam-diam di tray). Gak berlaku
                // pas update / restart PC (itu udah diurus nyala otomatis), dan cuma kalau udah jalan ≥ 60 detik.
                try { RegisterApplicationRestart("--autostart", 4 /* RESTART_NO_PATCH */ | 8 /* RESTART_NO_REBOOT */); } catch { }
                try { SetProcessDPIAware(); } catch { }
                // Jaring pengaman: error yang gak keduga dicatat ke error.log, bukan bikin program mati diam-diam
                // atau munculin dialog crash di tray.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { LogError(e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { LogError(e.ExceptionObject as Exception); };
                TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e)
                {
                    e.SetObserved();
                    // Sambungan soundboard yang putus di tengah jalan (tab ditutup/di-refresh) itu wajar: gak usah dicatet.
                    bool benign = e.Exception.Flatten().InnerExceptions.All(x =>
                        x is HttpListenerException || x is WebSocketException || x is ObjectDisposedException || x is OperationCanceledException);
                    if (!benign) LogError(e.Exception);
                };
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(args.Contains("--show"), args.Contains("--autostart")));
            }
            return 0;
        }

        public static bool Snapshotting;   // mode motret: jangan ngubah apa-apa di sistem

        // error.log di sebelah exe (atau AppData kalau gak bisa), maksimal ~256 KB.
        internal static void LogError(Exception ex)
        {
            if (ex == null) return;
            foreach (var cfg in Store.Candidates())
            {
                try
                {
                    string log = Path.Combine(Path.GetDirectoryName(cfg), "error.log");
                    Directory.CreateDirectory(Path.GetDirectoryName(log));
                    if (File.Exists(log) && new FileInfo(log).Length > 256 * 1024) File.Delete(log);
                    File.AppendAllText(log, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + ex + "\r\n\r\n", Encoding.UTF8);
                    return;
                }
                catch { }
            }
        }

        // Motret jendela ke file PNG (buat ngecek tampilan), terus langsung keluar.
        static int Snapshot(string path)
        {
            Snapshotting = true;
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var f = new MainForm(true, true);
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-10000, -10000);
            f.Show();
            Application.DoEvents();
            using (var bmp = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            f.ExitForReal();
            return 0;
        }

        // Ngecek MIDI & audio tanpa buka jendela. Volume cuma diset ulang ke angka yang barusan dibaca (gak berubah).
        static int SelfTest(string path)
        {
            var sb = new StringBuilder();
            int code = 0;
            try
            {
                sb.AppendLine("== MIDI input ==");
                foreach (var m in MidiInput.List())
                {
                    bool ok = m.Open();
                    sb.AppendLine(m.Id + ": " + m.Name + " -> " + (ok ? "kebuka" : "gagal, error " + m.Error));
                    m.Dispose();
                }
                // Cuma didaftar (gak dibuka), biar gak rebutan sama Knob Mixer yang lagi jalan.
                sb.AppendLine("== MIDI Bluetooth (port Windows) ==");
                try
                {
                    var bt = WinRt.Run(Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(Windows.Devices.Midi.MidiInPort.GetDeviceSelector()));
                    if (bt.Wait(8000))
                    {
                        foreach (var d in bt.Result)
                            if (d.Id.IndexOf(".BLE", StringComparison.OrdinalIgnoreCase) >= 0) sb.AppendLine(d.Name);
                    }
                    else sb.AppendLine("kelamaan (lebih dari 8 detik)");
                }
                catch (Exception ex) { sb.AppendLine("error: " + ex.Message); }
                sb.AppendLine("== Tempat nyimpen setelan ==");
                foreach (var f in Store.Candidates())
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(f));
                        string t = f + ".writetest";
                        File.WriteAllText(t, "x");
                        File.Delete(t);
                        sb.AppendLine(f + " -> bisa ditulis" + (File.Exists(f) ? " (udah ada setelan)" : ""));
                    }
                    catch (Exception ex) { sb.AppendLine(f + " -> GAGAL: " + ex.Message); }
                }
                Guid ctx = AudioApi.EventCtx;
                sb.AppendLine("== Volume utama ==");
                var ep = AudioApi.GetMasterEndpoint();
                float mv, mv2;
                ep.GetMasterVolumeLevelScalar(out mv);
                ep.SetMasterVolumeLevelScalar(mv, ref ctx);
                ep.GetMasterVolumeLevelScalar(out mv2);
                sb.AppendLine("baca " + mv.ToString("0.000") + ", set ke angka yang sama -> " + mv2.ToString("0.000"));
                sb.AppendLine("== Aplikasi ==");
                bool tested = false;
                foreach (var s in AudioApi.GetSessions())
                {
                    float v;
                    s.Vol.GetMasterVolume(out v);
                    sb.AppendLine(s.Key + " | " + s.Label + " | pid " + s.Pid + " | volume " + v.ToString("0.000"));
                    if (!tested && s.Key != "#system")
                    {
                        float v2;
                        s.Vol.SetMasterVolume(v, ref ctx);
                        s.Vol.GetMasterVolume(out v2);
                        sb.AppendLine("   set ke angka yang sama -> " + v2.ToString("0.000"));
                        tested = true;
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("ERROR: " + ex); code = 1; }
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            return code;
        }
    }
}
