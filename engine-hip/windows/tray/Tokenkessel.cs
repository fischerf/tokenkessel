// Tokenkessel, tray launcher for local LLM servers: starts/stops qwen4_hip_server or llama-server in the background,
// shows its state in the notification area (like Ollama), a status dashboard (tiles + history charts from /metrics and
// the Windows GPU performance counters), an optional always-on-top mini widget and a settings dialog. UI in German or English.
// Build: engine-hip\windows\tray\build-tray.ps1 (C# 7.3, .NET Framework 4.8, WinForms; no extra installs).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Tokenkessel")]   // name shown by Task Manager and Windows notifications
[assembly: AssemblyProduct("Tokenkessel")]

namespace Tokenkessel
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            // Helper mode for the GPU list (settings dialog, server start, console launchers): runs in a short-lived
            // child process so the tray itself never loads the HIP runtime or holds a GPU context.
            if (args.Length > 0 && args[0] == "--list-gpus") return GpuProbe.PrintDevices();
            try { SetProcessDPIAware(); } catch { }
            Ui.Init();
            bool created;
            // Names from before the rename (Qwen4Tray.exe): the old and the new tray must never run side by side.
            using (var mutex = new Mutex(true, "Qwen4EngineTray_SingleInstance", out created))
            using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Qwen4EngineTray_ShowStatus"))
            {
                if (!created)
                {
                    showEvent.Set(); // already running: ask that instance to open its status window
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var ctx = new TrayContext();
                var listener = new Thread(() =>
                {
                    while (showEvent.WaitOne()) ctx.ShowStatusFromOtherThread();
                }) { IsBackground = true };
                listener.Start();
                Application.Run(ctx);
            }
            return 0;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // GPU selection. The server uses HIP device 0, but HIP enumerates every AMD GPU: on a desktop with a Ryzen iGPU
    // that is device 0 and the discrete card device 1; on the laptop with the eGPU the XTX is the only AMD device.
    // The tray lists the HIP devices (child process "--list-gpus") and starts the server with HIP_VISIBLE_DEVICES set
    // to the chosen one. Gpu=auto picks the device with the most memory (iGPUs report shared RAM, still less).
    // ---------------------------------------------------------------------------------------------------------------
    sealed class HipDevice
    {
        public int Index;
        public string Name = "", Pci = "", Arch = ""; // Arch e.g. "gfx1100" ("" = unknown)
        public long TotalBytes;

        // The engine's kernels are built for gfx1100 only (RX 7900 XTX/XT/GRE, PRO W7800/W7900). Unknown = allowed.
        public bool Supported { get { return Arch.Length == 0 || Arch.StartsWith("gfx1100", StringComparison.OrdinalIgnoreCase); } }

        public string Label
        {
            get
            {
                return Index + ": " + Name + " · " + (TotalBytes / (1024.0 * 1024 * 1024)).ToString("0.0", Ui.Cul) + " GB" +
                       (Arch.Length > 0 ? " · " + Arch : "");
            }
        }
    }

    static class GpuProbe
    {
        [DllImport("amdhip64_7.dll")] static extern int hipGetDeviceCount(out int count);
        [DllImport("amdhip64_7.dll")] static extern int hipDeviceGetName(StringBuilder name, int len, int device);
        [DllImport("amdhip64_7.dll")] static extern int hipDeviceTotalMem(out UIntPtr bytes, int device);
        [DllImport("amdhip64_7.dll")] static extern int hipDeviceGetPCIBusId(StringBuilder id, int len, int device);
        [DllImport("amdhip64_7.dll", EntryPoint = "hipGetDevicePropertiesR0600")] static extern int hipGetDeviceProperties(IntPtr prop, int device);

        // gcnArchName ("gfx1100", possibly with ":feature" suffixes) from hipDeviceProp_t. The struct layout differs between
        // HIP versions, so it is filled into a large zeroed buffer and the first "gfx…" string is taken. "" = unknown.
        static string ArchOf(int device)
        {
            const int size = 65536;
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                var zero = new byte[size];
                Marshal.Copy(zero, 0, p, size);
                if (hipGetDeviceProperties(p, device) != 0) return "";
                var b = new byte[size];
                Marshal.Copy(p, b, 0, size);
                string s = Encoding.ASCII.GetString(b);
                for (int i = s.IndexOf("gfx", StringComparison.Ordinal); i >= 0; i = s.IndexOf("gfx", i + 3, StringComparison.Ordinal))
                {
                    if (i > 0 && b[i - 1] != 0) continue; // must start a string (not inside the marketing name)
                    int e = s.IndexOf('\0', i);
                    string a = s.Substring(i, (e < 0 ? s.Length : e) - i);
                    int colon = a.IndexOf(':');
                    return colon > 0 ? a.Substring(0, colon) : a;
                }
                return "";
            }
            catch { return ""; }
            finally { Marshal.FreeHGlobal(p); }
        }

        // Child-process mode: one line per HIP device "index<TAB>bytes<TAB>pci<TAB>arch<TAB>name"; exit code 0 = ok,
        // 2 = HIP runtime missing (count 0 / no device is printed as no lines with exit code 0).
        public static int PrintDevices()
        {
            var o = new StringBuilder();
            int rc = 0;
            try
            {
                int n;
                if (hipGetDeviceCount(out n) != 0) n = 0; // hipErrorNoDevice etc.
                for (int i = 0; i < n; i++)
                {
                    var name = new StringBuilder(256);
                    var pci = new StringBuilder(64);
                    UIntPtr bytes;
                    if (hipDeviceGetName(name, name.Capacity, i) != 0) name.Clear().Append("?");
                    if (hipDeviceTotalMem(out bytes, i) != 0) bytes = UIntPtr.Zero;
                    if (hipDeviceGetPCIBusId(pci, pci.Capacity, i) != 0) pci.Clear();
                    o.Append(i).Append('\t').Append((ulong)bytes).Append('\t').Append(pci).Append('\t').Append(ArchOf(i)).Append('\t')
                     .Append(name.ToString().Replace('\t', ' ')).Append('\n');
                }
            }
            catch (Exception ex) { o.Append("ERROR\t").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n'); rc = 2; }
            try { var so = Console.OpenStandardOutput(); var b = Encoding.UTF8.GetBytes(o.ToString()); so.Write(b, 0, b.Length); so.Flush(); } catch { }
            return rc;
        }

        // Lists the HIP devices via a child process. Returns null (err set) if the probe itself failed.
        public static List<HipDevice> List(out string err)
        {
            err = null;
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, "--list-gpus")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
                };
                psi.EnvironmentVariables.Remove("HIP_VISIBLE_DEVICES"); // always see every device (indices = unfiltered)
                using (var p = Process.Start(psi))
                {
                    var read = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } err = "GPU probe timed out"; return null; }
                    var list = new List<HipDevice>();
                    foreach (var line in read.Result.Split('\n'))
                    {
                        var f = line.TrimEnd('\r').Split('\t');
                        if (f.Length >= 2 && f[0] == "ERROR") { err = f[1]; return null; }
                        if (f.Length < 5) continue;
                        int idx; long bytes;
                        if (!int.TryParse(f[0], out idx) || !long.TryParse(f[1], out bytes)) continue;
                        list.Add(new HipDevice { Index = idx, TotalBytes = bytes, Pci = f[2], Arch = f[3], Name = f[4] });
                    }
                    return list;
                }
            }
            catch (Exception ex) { err = ex.Message; return null; }
        }

        // Supported (gfx1100) device with the most memory; null = none. anyArch (llama.cpp backend): any AMD GPU.
        public static HipDevice PickAuto(List<HipDevice> devs, bool anyArch = false)
        {
            HipDevice best = null;
            foreach (var d in devs) if ((anyArch || d.Supported) && (best == null || d.TotalBytes > best.TotalBytes)) best = d;
            return best;
        }

        public static string Describe(List<HipDevice> devs)
        {
            var sb = new StringBuilder();
            foreach (var d in devs) sb.Append(sb.Length > 0 ? "; " : "").Append(d.Label);
            return sb.ToString();
        }

        // Resolves the Gpu setting against the device list: null = not found.
        public static HipDevice Pick(List<HipDevice> devs, string setting, bool anyArch = false)
        {
            if (devs == null || devs.Count == 0) return null;
            if (Settings.IsAutoGpu(setting)) return PickAuto(devs, anyArch);
            foreach (var d in devs) if (d.Index.ToString(CultureInfo.InvariantCulture) == setting.Trim()) return d;
            return null;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Vulkan build of llama.cpp (ggml-vulkan.dll next to llama-server.exe): HIP_VISIBLE_DEVICES has no effect and
    // llama.cpp would split the model over every Vulkan device, the Ryzen iGPU included. The tray lists the Vulkan
    // devices ("llama-server --list-devices") and passes "--device VulkanN" for the chosen GPU.
    // ---------------------------------------------------------------------------------------------------------------
    sealed class VkDevice
    {
        public string Id = "", Name = "";   // "Vulkan0", "AMD Radeon RX 7900 XTX"
        public long TotalMiB;
    }

    static class VkProbe
    {
        static readonly System.Text.RegularExpressions.Regex Line =
            new System.Text.RegularExpressions.Regex(@"^\s*(Vulkan\d+)\s*:\s*(.+?)\s*\((\d+)\s*MiB");

        public static bool IsVulkanBuild(string exe)
        {
            try { return File.Exists(Path.Combine(Path.GetDirectoryName(exe), "ggml-vulkan.dll")); } catch { return false; }
        }

        // null (err set) = probe failed.
        public static List<VkDevice> List(string exe, out string err)
        {
            err = null;
            try
            {
                var psi = new ProcessStartInfo(exe, "--list-devices")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(exe)
                };
                using (var p = Process.Start(psi))
                {
                    var o = p.StandardOutput.ReadToEndAsync();
                    var e = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } err = "llama-server --list-devices timed out"; return null; }
                    var list = new List<VkDevice>();
                    foreach (var line in (o.Result + "\n" + e.Result).Split('\n'))
                    {
                        var m = Line.Match(line);
                        if (m.Success)
                            list.Add(new VkDevice { Id = m.Groups[1].Value, Name = m.Groups[2].Value,
                                                    TotalMiB = long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) });
                    }
                    return list;
                }
            }
            catch (Exception ex) { err = ex.Message; return null; }
        }

        // The Vulkan device of the chosen HIP device: same name, about the same memory (the n-th one if several cards
        // share the name); without a HIP device (probe failed, non-AMD GPU) the one with the most memory.
        public static VkDevice Match(List<VkDevice> vk, List<HipDevice> hip, HipDevice dev)
        {
            if (vk == null || vk.Count == 0) return null;
            if (dev != null)
            {
                Func<string, string, bool> same = (a, b) =>
                    a.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0 || b.IndexOf(a, StringComparison.OrdinalIgnoreCase) >= 0;
                long mib = dev.TotalBytes / 1048576;
                var cands = vk.FindAll(v => same(v.Name, dev.Name) && (mib == 0 || Math.Abs(v.TotalMiB - mib) <= mib / 10));
                if (cands.Count > 0)
                {
                    int nth = 0;
                    if (hip != null) foreach (var h in hip) if (h.Index < dev.Index && same(h.Name, dev.Name)) nth++;
                    return cands[Math.Min(nth, cands.Count - 1)];
                }
            }
            VkDevice best = null;
            foreach (var v in vk) if (best == null || v.TotalMiB > best.TotalMiB) best = v;
            return best;
        }

        public static bool HasDeviceArg(string args)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(" " + (args ?? "") + " ", @"\s(--device|-dev)[\s=]");
        }

        public static bool HasDraftModel(string args)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(" " + (args ?? "") + " ", @"\s(-md|--model-draft)[\s=]");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Model path: Model= may be a folder (searched up to 3 levels deep, shallowest first) or a GGUF file. Split models
    // resolve to shard 1 ("-00001-of-0000N.gguf"); mmproj-* (vision projector) and mtp-* (standalone MTP heads) are skipped.
    // ---------------------------------------------------------------------------------------------------------------
    static class ModelPath
    {
        static readonly System.Text.RegularExpressions.Regex Shard =
            new System.Text.RegularExpressions.Regex(@"-(\d{5})-of-(\d{5})\.gguf$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        static readonly object gate = new object();
        static string cacheKey, cacheFile, cacheErr;
        static int cacheCount;
        static DateTime cacheAt;

        public static string Resolve(string path, string ext = "gguf") { string err; int n; return Resolve(path, out err, out n, ext); }

        // Returns the GGUF file to pass to -m, or null (err set). count = number of candidate models in the folder.
        // ext: file type searched in a folder ("gguf", or "basalt" for Krater).
        public static string Resolve(string path, out string err, out int count, string ext = "gguf")
        {
            path = (path ?? "").Trim().Trim('"');
            string key = ext + "|" + path;
            lock (gate)
            {
                if (key == cacheKey && (DateTime.Now - cacheAt).TotalSeconds < 5) { err = cacheErr; count = cacheCount; return cacheFile; }
                string f = ResolveUncached(path, ext, out err, out count);
                cacheKey = key; cacheFile = f; cacheErr = err; cacheCount = count; cacheAt = DateTime.Now;
                return f;
            }
        }

        static string ResolveUncached(string path, string ext, out string err, out int count)
        {
            err = null; count = 0;
            if (path.Length == 0) { err = L.T("kein Modell angegeben", "no model set"); return null; }
            try
            {
                if (File.Exists(path)) { count = 1; return FirstShard(path); }
                if (!Directory.Exists(path)) { err = L.T("Ordner/Datei nicht gefunden", "folder/file not found"); return null; }
                var level = new List<string> { path };
                int dirs = 0;
                for (int depth = 0; depth <= 3 && level.Count > 0; depth++)
                {
                    var found = new List<string>();
                    var next = new List<string>();
                    foreach (var d in level)
                    {
                        if (++dirs > 300) break;
                        try { foreach (var f in Directory.GetFiles(d, "*." + ext)) if (IsModelFile(f)) found.Add(f); } catch { }
                        try { next.AddRange(Directory.GetDirectories(d)); } catch { }
                    }
                    if (found.Count > 0)
                    {
                        found.Sort(StringComparer.OrdinalIgnoreCase);
                        count = found.Count;
                        return found[0];
                    }
                    next.Sort(StringComparer.OrdinalIgnoreCase);
                    level = next;
                }
                err = L.T("keine Modelldatei (*." + ext + ") im Ordner", "no model file (*." + ext + ") in the folder");
                return null;
            }
            catch (Exception ex) { err = ex.Message; return null; }
        }

        static bool IsModelFile(string file)
        {
            string n = Path.GetFileName(file).ToLowerInvariant();
            if (n.StartsWith("mmproj") || n.StartsWith("mtp-")) return false;
            // Speculative-decoding drafters shipped next to the model (e.g. "...-DFlash-Q4_K_M.gguf") would sort first.
            if (n.Contains("dflash") || n.Contains("drafter") || n.Contains("-draft-") || n.StartsWith("draft-")) return false;
            var m = Shard.Match(n);
            return !m.Success || m.Groups[1].Value == "00001";
        }

        static string FirstShard(string file)
        {
            var m = Shard.Match(file);
            if (!m.Success || m.Groups[1].Value == "00001") return file;
            string first = file.Substring(0, m.Index) + "-00001-of-" + m.Groups[2].Value + ".gguf";
            return File.Exists(first) ? first : file;
        }

        // Vision projector of a model: mmproj-*.gguf in the model file's folder or up to two folders above it
        // (unsloth layout: <repo>\mmproj-F16.gguf next to <repo>\UD-IQ4_XS\<model>.gguf). A folder above the model's
        // own one only counts if its name (without "-GGUF") is part of the model file name, so that a stray projector
        // of another model in e.g. Downloads\ is never used. F16 is preferred over BF16 and other types. null = none.
        public static string FindMmproj(string modelFile)
        {
            try
            {
                string dir = Path.GetDirectoryName(modelFile);
                string stem = Path.GetFileNameWithoutExtension(modelFile).ToLowerInvariant();
                for (int up = 0; up <= 2 && !string.IsNullOrEmpty(dir); up++)
                {
                    if (up > 0)
                    {
                        string n = Path.GetFileName(dir).ToLowerInvariant();
                        if (n.EndsWith("-gguf")) n = n.Substring(0, n.Length - 5);
                        if (n.Length < 4 || !stem.Contains(n)) { dir = Path.GetDirectoryName(dir); continue; }
                    }
                    var c = new List<string>(Directory.GetFiles(dir, "mmproj*.gguf"));
                    if (c.Count > 0)
                    {
                        Func<string, int> rank = f =>
                        {
                            string n = Path.GetFileName(f).ToLowerInvariant();
                            return n.Contains("-f16") ? 0 : n.Contains("-bf16") ? 1 : n.Contains("f32") ? 3 : 2;
                        };
                        c.Sort((x, y) => rank(x) != rank(y) ? rank(x) - rank(y) : string.Compare(x, y, StringComparison.OrdinalIgnoreCase));
                        return c[0];
                    }
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch { }
            return null;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // UI language: German or English (Language = auto|de|en; auto = Windows display language).
    // ---------------------------------------------------------------------------------------------------------------
    static class L
    {
        public static bool De;

        public static void Apply(string mode)
        {
            De = mode == "de" || (mode != "en" && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de");
        }

        public static string T(string de, string en) { return De ? de : en; }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Settings: run\settings.ini (key=value) in the project directory (or next to the exe in the portable package).
    // Backend = engine (qwen4_hip_server, Qwen4-35B-A3B UD-IQ4_XS only), llama (llama-server from a llama.cpp release,
    // any GGUF it supports) or krater (basalt.exe of a Krater checkout, *.basalt packs; experimental, not in the package). Each backend keeps its own program, model, model ID and extra arguments; host, port,
    // context, KV format, GPU, reasoning on/off and sampling are shared.
    // ---------------------------------------------------------------------------------------------------------------
    sealed class Settings
    {
        // Default: the folder models\ inside the tray folder (portable) or the project root; set the real folder in the settings dialog.
        public const string DefaultModelDir = "models";
        public const int MaxCtxEngine = 262144, MaxCtxLlama = 1048576;

        public string Root, RunDir, File, DefaultServerExe, ServerExe, Model, Host = "127.0.0.1", Alias = "qwen4-35b-a3b",
                      OllamaModel = "qwen4-35b-a3b:ud-iq4_xs", ExtraArgs = "", Kv = "q4_0", Theme = "auto", Language = "auto",
                      Temp = "", TopP = "", TopK = "", MinP = "", Presence = "", Gpu = "auto",
                      Backend = "engine", DefaultLlamaExe, LlamaExe, LlamaModel, LlamaAlias = "local-model", LlamaArgs = "",
                      Vision = "gpu", LlamaVision = "gpu",
                      DefaultKraterExe, KraterExe, KraterModel, KraterAlias = "qwen4-35b-a3b", KraterArgs = DefaultKraterArgs, KraterVision = "gpu";
        // Same memory settings as Krater's own presets for a 24 GB card (without the conversation cache on disk). The first
        // two exist only for mixture-of-experts packs (Qwen4); Krater refuses them for others (Glimmer). --ple-io direct reads the
        // n-gram table from the SSD; "ram" locks 10.7 GB for it, was not faster and made Krater abort requests at 32 GB RAM.
        public const string DefaultKraterArgs = "--resident-experts --ple-io direct --vram-reserve-mib 700 --prompt-cache 6 --checkpoint-pool-mib 2048 " +
                                                "--conversation-cache-mib 2048 --conversation-cache-slots 2";
        public static readonly string[] Backends = { "engine", "llama", "krater" };
        // Runtime only (not saved): llama-server's image encoder was moved to the CPU because the VRAM was full (see
        // TrayContext.CheckLlamaVisionFit).
        public bool VisionForceCpu;
        public int Port = 8085, Mtp = 1, Ctx = 131072, DraftVocab = 49152, VramMargin = 1024, MiniOpacity = 92,
                   MiniX = int.MinValue, MiniY = int.MinValue;
        public bool AutoStartServer = true, Reasoning = true, ReasoningPreserve = true, ShowMini;

        public static Settings Defaults()
        {
            var s = new Settings();
            // Portable package (dist zip): qwen4_hip_server.exe lies next to the tray exe -> everything relative to that folder.
            // Development tree: the exe is in <root>\engine-hip\windows\tray\bin and the server in <root>\src\...\build-win.
            string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            string localServer = Path.Combine(exeDir, "qwen4_hip_server.exe");
            bool portable = System.IO.File.Exists(localServer);
            s.Root = portable ? exeDir : FindRoot();
            s.RunDir = Path.Combine(s.Root, "run");
            s.File = Path.Combine(s.RunDir, "settings.ini");
            s.DefaultServerExe = portable ? localServer : Path.Combine(s.Root, @"src\rdna3-qwen4-opt\engine\build-win\qwen4_hip_server.exe");
            s.ServerExe = s.DefaultServerExe;
            s.Model = Path.Combine(s.Root, DefaultModelDir);
            // llama.cpp: unpack a release zip (win-hip-radeon or win-vulkan) into the folder llama.cpp\ next to the tray.
            s.DefaultLlamaExe = Path.Combine(s.Root, @"llama.cpp\llama-server.exe");
            s.LlamaExe = s.DefaultLlamaExe;
            s.LlamaModel = Path.Combine(s.Root, DefaultModelDir);
            // Krater: a checkout of github.com/syntstar/krater with its own build and .venv (see KraterDirs).
            s.DefaultKraterExe = Path.Combine(s.Root, @"krater\bin\basalt.exe");
            s.KraterExe = s.DefaultKraterExe;
            s.KraterModel = Path.Combine(s.Root, DefaultModelDir);
            return s;
        }

        public bool Llama { get { return Backend == "llama"; } }
        public bool Krater { get { return Backend == "krater"; } }
        public int BackendIndex { get { return Math.Max(0, Array.IndexOf(Backends, Backend)); } }
        public string RunExe { get { return Krater ? KraterExe : Llama ? LlamaExe : ServerExe; } }      // program of the selected backend
        public string RunModel { get { return Krater ? KraterModel : Llama ? LlamaModel : Model; } }
        public string RunAlias { get { return Krater ? KraterAlias : Llama ? LlamaAlias : Alias; } }
        public string ModelExt { get { return Krater ? "basalt" : "gguf"; } }
        public int MaxCtx { get { return Llama ? MaxCtxLlama : MaxCtxEngine; } }
        public string BackendLabel { get { return BackendName(BackendIndex); } }
        public static string BackendName(int b) { return b == 2 ? "Krater" : b == 1 ? "llama.cpp" : "Qwen4"; }
        public static string BackendTitle(int b) { return b == 0 ? "Qwen4 Engine" : BackendName(b); }

        public static Settings Load()
        {
            var s = Defaults();
            Directory.CreateDirectory(s.RunDir);
            if (System.IO.File.Exists(s.File))
            {
                foreach (var raw in System.IO.File.ReadAllLines(s.File))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    int n;
                    switch (k)
                    {
                        case "Backend": s.Backend = Array.IndexOf(Backends, v.ToLowerInvariant()) >= 0 ? v.ToLowerInvariant() : "engine"; break;
                        case "ServerExe": s.ServerExe = v; break;
                        case "Model": s.Model = v; break;
                        case "LlamaExe": s.LlamaExe = v; break;
                        case "LlamaModel": s.LlamaModel = v; break;
                        case "LlamaAlias": s.LlamaAlias = v; break;
                        case "LlamaArgs": s.LlamaArgs = v; break;
                        case "KraterExe": s.KraterExe = v; break;
                        case "KraterModel": s.KraterModel = v; break;
                        case "KraterAlias": s.KraterAlias = v; break;
                        case "KraterArgs": s.KraterArgs = v; break;
                        case "Host": s.Host = v; break;
                        case "Alias": s.Alias = v; break;
                        case "OllamaModel": s.OllamaModel = v; break;
                        case "ExtraArgs": s.ExtraArgs = v; break;
                        case "Kv": s.Kv = v == "q8_0" ? "q8_0" : "q4_0"; break;
                        case "Theme": s.Theme = v; break;
                        case "Language": s.Language = v; break;
                        case "Temp": s.Temp = v; break;
                        case "TopP": s.TopP = v; break;
                        case "TopK": s.TopK = v; break;
                        case "MinP": s.MinP = v; break;
                        case "PresencePenalty": s.Presence = v; break;
                        case "Gpu": s.Gpu = NormGpu(v); break;
                        case "Port": if (int.TryParse(v, out n)) s.Port = n; break;
                        case "Mtp": if (int.TryParse(v, out n)) s.Mtp = Math.Max(0, Math.Min(3, n)); break;
                        case "Ctx": if (int.TryParse(v, out n)) s.Ctx = n; break;
                        case "DraftVocab": if (int.TryParse(v, out n)) s.DraftVocab = n; break;
                        case "VramMargin": if (int.TryParse(v, out n)) s.VramMargin = n; break;
                        case "MiniOpacity": if (int.TryParse(v, out n)) s.MiniOpacity = Math.Max(30, Math.Min(100, n)); break;
                        case "MiniX": if (int.TryParse(v, out n)) s.MiniX = n; break;
                        case "MiniY": if (int.TryParse(v, out n)) s.MiniY = n; break;
                        case "AutoStartServer": s.AutoStartServer = Bool(v); break;
                        case "Reasoning": s.Reasoning = Bool(v); break;
                        case "ReasoningPreserve": s.ReasoningPreserve = Bool(v); break;
                        case "ShowMini": s.ShowMini = Bool(v); break;
                        case "Vision": s.Vision = VisMode(v); break;
                        case "LlamaVision": s.LlamaVision = VisMode(v); break;
                        case "KraterVision": s.KraterVision = VisMode(v) == "off" ? "off" : "gpu"; break; // no CPU encoder, see BuildKraterArgs
                    }
                }
            }
            else s.Save();
            // Folder moved/copied: a stale absolute ServerExe from settings.ini falls back to the default location.
            if (!System.IO.File.Exists(s.ServerExe) && System.IO.File.Exists(s.DefaultServerExe)) s.ServerExe = s.DefaultServerExe;
            if (!System.IO.File.Exists(s.LlamaExe) && System.IO.File.Exists(s.DefaultLlamaExe)) s.LlamaExe = s.DefaultLlamaExe;
            if (!System.IO.File.Exists(s.KraterExe) && System.IO.File.Exists(s.DefaultKraterExe)) s.KraterExe = s.DefaultKraterExe;
            return s;
        }

        static bool Bool(string v) { return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase); }

        public static bool IsAutoGpu(string v) { return string.IsNullOrWhiteSpace(v) || v.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase); }

        public static string NormGpu(string v)
        {
            int n;
            return !IsAutoGpu(v) && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 0
                ? n.ToString(CultureInfo.InvariantCulture) : "auto";
        }

        public Settings Clone() { return (Settings)MemberwiseClone(); }

        public void Save()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Tokenkessel settings. Easiest: tray menu \"Settings...\"; edit by hand only while the tray is closed.");
            sb.AppendLine("# Backend = engine (qwen4_hip_server), llama (llama-server from llama.cpp) or krater (experimental)");
            sb.AppendLine("Backend=" + Backend);
            sb.AppendLine("ServerExe=" + ServerExe);
            sb.AppendLine("# Model = model folder (shard 1 of the GGUF inside is used) or a GGUF file");
            sb.AppendLine("Model=" + Model);
            sb.AppendLine("# llama.cpp backend: llama-server.exe, model folder/GGUF, model ID, extra arguments (e.g. -md drafter.gguf)");
            sb.AppendLine("LlamaExe=" + LlamaExe);
            sb.AppendLine("LlamaModel=" + LlamaModel);
            sb.AppendLine("LlamaAlias=" + LlamaAlias);
            sb.AppendLine("LlamaArgs=" + LlamaArgs);
            sb.AppendLine("# Krater backend (github.com/syntstar/krater, not in the package): <checkout>\\bin\\basalt.exe, *.basalt pack, model ID, extra arguments");
            sb.AppendLine("KraterExe=" + KraterExe);
            sb.AppendLine("KraterModel=" + KraterModel);
            sb.AppendLine("KraterAlias=" + KraterAlias);
            sb.AppendLine("KraterArgs=" + KraterArgs);
            sb.AppendLine("# Gpu = auto (AMD GPU with the most memory) or a HIP device index 0, 1, ... (sets HIP_VISIBLE_DEVICES; llama.cpp Vulkan build: --device VulkanN of that GPU)");
            sb.AppendLine("Gpu=" + Gpu);
            sb.AppendLine("Host=" + Host);
            sb.AppendLine("Port=" + Port);
            sb.AppendLine("Mtp=" + Mtp);
            sb.AppendLine("Ctx=" + Ctx);
            sb.AppendLine("Kv=" + Kv);
            sb.AppendLine("DraftVocab=" + DraftVocab);
            sb.AppendLine("VramMargin=" + VramMargin);
            sb.AppendLine("Reasoning=" + (Reasoning ? "1" : "0"));
            sb.AppendLine("ReasoningPreserve=" + (ReasoningPreserve ? "1" : "0"));
            sb.AppendLine("# Image input (mmproj-*.gguf next to the model), Vision = engine, LlamaVision = llama.cpp: gpu (VRAM, faster;");
            sb.AppendLine("# falls back to the CPU when the VRAM is full), cpu (system RAM, no VRAM) or off");
            sb.AppendLine("Vision=" + Vision);
            sb.AppendLine("LlamaVision=" + LlamaVision);
            sb.AppendLine("KraterVision=" + KraterVision);
            sb.AppendLine("# Default sampling when the client sends none (empty = server default)");
            sb.AppendLine("Temp=" + Temp);
            sb.AppendLine("TopP=" + TopP);
            sb.AppendLine("TopK=" + TopK);
            sb.AppendLine("MinP=" + MinP);
            sb.AppendLine("PresencePenalty=" + Presence);
            sb.AppendLine("Alias=" + Alias);
            sb.AppendLine("OllamaModel=" + OllamaModel);
            sb.AppendLine("ExtraArgs=" + ExtraArgs);
            sb.AppendLine("AutoStartServer=" + (AutoStartServer ? "1" : "0"));
            sb.AppendLine("# Tray UI: Language = auto|de|en, Theme = auto|dark|light; mini widget on the desktop");
            sb.AppendLine("Language=" + Language);
            sb.AppendLine("Theme=" + Theme);
            sb.AppendLine("ShowMini=" + (ShowMini ? "1" : "0"));
            sb.AppendLine("MiniOpacity=" + MiniOpacity);
            sb.AppendLine("MiniX=" + (MiniX == int.MinValue ? "" : MiniX.ToString(CultureInfo.InvariantCulture)));
            sb.AppendLine("MiniY=" + (MiniY == int.MinValue ? "" : MiniY.ToString(CultureInfo.InvariantCulture)));
            try { System.IO.File.WriteAllText(File, sb.ToString(), new UTF8Encoding(false)); } catch { }
        }

        public string ApiUrl { get { return "http://" + Host + ":" + Port + "/v1"; } }
        public string BaseUrl { get { return "http://" + (Host == "0.0.0.0" ? "127.0.0.1" : Host) + ":" + Port; } }

        public string BuildArgs() { return Krater ? BuildKraterArgs() : Llama ? BuildLlamaArgs() : BuildEngineArgs(); }

        // Folders of a Krater checkout, from <checkout>\bin\basalt.exe: its Python environment and the ROCm runtime with the
        // hipBLASLt kernels (runtime\ in or next to the checkout, else the SDK that Krater's install.ps1 puts into .rocm\).
        // null = not found.
        public string KraterRoot { get { try { return Path.GetDirectoryName(Path.GetDirectoryName(KraterExe)) ?? ""; } catch { return ""; } } }
        public string KraterPython { get { return Path.Combine(KraterRoot, @".venv\Scripts\python.exe"); } }
        public string KraterRuntime()
        {
            string root = KraterRoot;
            if (root.Length == 0) return null;
            foreach (var d in new[] { Path.Combine(root, "runtime"), Path.Combine(Path.GetDirectoryName(root) ?? root, "runtime"),
                                      Path.Combine(root, @".rocm\Lib\site-packages\_rocm_sdk_devel") })
                if (Directory.Exists(d)) return d;
            return null;
        }

        // Krater ("basalt serve", a Python server that starts the engine process): KV q8_0 = its int8 cache, q4_0 = nvfp4.
        // Images: only "dynamic" (encoder in the engine process); "cpu" needs basalt-vision.exe, without it Krater does not start.
        // The tray shows one GPU to HIP, so it is always --gpu 0. Without --lazy the model loads at once.
        string BuildKraterArgs()
        {
            var a = new StringBuilder();
            a.Append("serve --python ").Append(Quote(KraterPython))
             .Append(" --model ").Append(Quote(ModelPath.Resolve(KraterModel, "basalt") ?? KraterModel)).Append(" --alias ").Append(Quote(KraterAlias))
             .Append(" --host ").Append(Host).Append(" --port ").Append(Port).Append(" --gpu 0")
             .Append(" --max-context ").Append(Ctx).Append(" --kv ").Append(Kv == "q8_0" ? "int8" : "nvfp4")
             .Append(" --vision ").Append(KraterVision == "off" ? "off" : "dynamic").Append(" --fit-max-tokens");
            if (!Reasoning) a.Append(" --reasoning-effort none");
            AppendOpt(a, "--temperature", Temp);
            AppendOpt(a, "--top-p", TopP);
            AppendOpt(a, "--top-k", TopK);
            AppendOpt(a, "--min-p", MinP);
            AppendOpt(a, "--presence-penalty", Presence);
            if (!string.IsNullOrWhiteSpace(KraterArgs)) a.Append(' ').Append(KraterArgs.Trim());
            return a.ToString();
        }

        // llama-server (llama.cpp release from 2025-09 or later: "-fa on" syntax): all layers on the GPU, one slot with the
        // whole context (like the engine), quantized KV cache (needs flash attention), Jinja chat template, /metrics for
        // the tray. Reasoning off = --reasoning-budget 0. Vision projector: LlamaMmproj(); draft model etc. go into LlamaArgs.
        string BuildLlamaArgs()
        {
            var a = new StringBuilder();
            a.Append("-m ").Append(Quote(ModelPath.Resolve(LlamaModel) ?? LlamaModel));
            if (!string.IsNullOrWhiteSpace(LlamaAlias)) a.Append(" --alias ").Append(Quote(LlamaAlias));
            a.Append(" -c ").Append(Ctx).Append(" -ngl 999 -fa on -ctk ").Append(Kv).Append(" -ctv ").Append(Kv)
             .Append(" -np 1 --jinja --metrics");
            if (!Reasoning) a.Append(" --reasoning-budget 0");
            a.Append(" --host ").Append(Host).Append(" --port ").Append(Port);
            AppendOpt(a, "--temp", Temp);
            AppendOpt(a, "--top-p", TopP);
            AppendOpt(a, "--top-k", TopK);
            AppendOpt(a, "--min-p", MinP);
            AppendOpt(a, "--presence-penalty", Presence);
            string mmproj = LlamaMmproj();
            if (mmproj != null)
            {
                a.Append(" --mmproj ").Append(Quote(mmproj));
                if (!LlamaVisionOnGpu) a.Append(" --no-mmproj-offload");
            }
            if (!string.IsNullOrWhiteSpace(LlamaArgs)) a.Append(' ').Append(LlamaArgs.Trim());
            return a.ToString();
        }

        // Vision projector for llama-server (null = none): LlamaVision=off or a projector option of its own in LlamaArgs
        // (-mm/--mmproj/--no-mmproj...) -> none; otherwise mmproj-*.gguf next to LlamaModel. LlamaVision=cpu (or the
        // automatic fallback) keeps it in system RAM (--no-mmproj-offload), gpu loads it into VRAM.
        public string LlamaMmproj()
        {
            if (LlamaVision == "off" || System.Text.RegularExpressions.Regex.IsMatch(" " + (LlamaArgs ?? ""), @"\s(-mm|--mmproj|--no-mmproj)")) return null;
            string model = ModelPath.Resolve(LlamaModel);
            return model == null ? null : ModelPath.FindMmproj(model);
        }

        string BuildEngineArgs()
        {
            var a = new StringBuilder();
            a.Append("-m ").Append(Quote(ModelPath.Resolve(Model) ?? Model)).Append(" --alias ").Append(Quote(Alias))
             .Append(" -c ").Append(Ctx).Append(" --kv ").Append(Kv).Append(" --mtp ").Append(Mtp)
             .Append(" --draft-vocab ").Append(DraftVocab).Append(" --vram-margin ").Append(VramMargin)
             .Append(" --reasoning ").Append(Reasoning ? "on" : "off")
             .Append(ReasoningPreserve ? " --reasoning-preserve" : " --no-reasoning-preserve")
             .Append(" --host ").Append(Host).Append(" --port ").Append(Port);
            AppendOpt(a, "--temp", Temp);
            AppendOpt(a, "--top-p", TopP);
            AppendOpt(a, "--top-k", TopK);
            AppendOpt(a, "--min-p", MinP);
            AppendOpt(a, "--presence-penalty", Presence);
            string mmproj = EngineMmproj();
            bool ownMmproj = Vision != "off" && (ExtraArgs ?? "").IndexOf("--mmproj", StringComparison.OrdinalIgnoreCase) >= 0;
            if (mmproj != null || ownMmproj)
            {
                if (mmproj != null) a.Append(" --mmproj ").Append(Quote(mmproj));
                string lib = VisionLibDir();
                if (lib != null && (ExtraArgs ?? "").IndexOf("--vision-lib", StringComparison.OrdinalIgnoreCase) < 0) a.Append(" --vision-lib ").Append(Quote(lib));
                if ((ExtraArgs ?? "").IndexOf("--vision-device", StringComparison.OrdinalIgnoreCase) < 0) a.Append(" --vision-device ").Append(Vision);
            }
            if (!string.IsNullOrWhiteSpace(ExtraArgs)) a.Append(' ').Append(ExtraArgs.Trim());
            return a.ToString();
        }

        // gpu | cpu | off (old values: auto and a path = gpu)
        public static string VisMode(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            return v == "off" || v == "cpu" ? v : "gpu";
        }

        // llama-server's image encoder in VRAM: LlamaVision=gpu and no automatic CPU fallback in this session.
        public bool LlamaVisionOnGpu { get { return LlamaVision == "gpu" && !VisionForceCpu; } }

        // Server signature without the runtime fallback (the fallback is remembered for exactly this configuration).
        public string SignatureNoForce()
        {
            bool f = VisionForceCpu;
            VisionForceCpu = false;
            try { return ServerSignature(); } finally { VisionForceCpu = f; }
        }

        // Vision projector for the engine (null = text only): Vision=off or an explicit --mmproj in ExtraArgs -> none,
        // otherwise mmproj-*.gguf next to the model. The engine decides about GPU/CPU itself (--vision-device).
        public string EngineMmproj()
        {
            if (Vision == "off" || (ExtraArgs ?? "").IndexOf("--mmproj", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            string model = ModelPath.Resolve(Model);
            return model == null ? null : ModelPath.FindMmproj(model);
        }

        // llama.cpp release folder with mtmd.dll for the engine's vision encoder: the bundled llama.cpp\, else LlamaExe's
        // folder. null = the server's default (<server dir>\llama.cpp).
        string VisionLibDir()
        {
            foreach (var exe in new[] { DefaultLlamaExe, LlamaExe })
            {
                if (string.IsNullOrEmpty(exe)) continue;
                string d = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(d) && System.IO.File.Exists(Path.Combine(d, "mtmd.dll"))) return d;
            }
            return null;
        }

        public string ServerSignature() { return Backend + "|" + RunExe + "|gpu=" + Gpu + "|" + BuildArgs(); }

        static void AppendOpt(StringBuilder a, string flag, string v)
        {
            if (!string.IsNullOrWhiteSpace(v)) a.Append(' ').Append(flag).Append(' ').Append(v.Trim());
        }

        // Accepts "0,7" and "0.7"; empty is valid (= server default). Returns the invariant form.
        public static bool TryNum(string v, bool integer, out string norm)
        {
            norm = "";
            v = (v ?? "").Trim().Replace(',', '.');
            if (v.Length == 0) return true;
            double d;
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d) || d < 0) return false;
            if (integer && Math.Abs(d - Math.Round(d)) > 1e-9) return false;
            norm = d.ToString(integer ? "0" : "0.###", CultureInfo.InvariantCulture);
            return true;
        }

        public static string Quote(string s) { return "\"" + s + "\""; }

        static string FindRoot()
        {
            // The exe lives in <root>\engine-hip\windows\tray\bin; walk up until the repository root (engine-hip\windows) is found.
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            for (var d = dir; d != null; d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, @"engine-hip\windows")) && System.IO.File.Exists(Path.Combine(d.FullName, "README.md")))
                    return d.FullName;
            return dir.FullName;
        }
    }

    enum ServerState { Stopped, Starting, Ready, Error }

    // ---------------------------------------------------------------------------------------------------------------
    // History: GPU/VRAM samples every 2 s (kept 2 h) and one point per finished request.
    // ---------------------------------------------------------------------------------------------------------------
    sealed class Sample
    {
        public DateTime T;
        public double GpuSrv = double.NaN, GpuOther = double.NaN, VramSrv = double.NaN, VramOther = double.NaN,
                      Cpu = double.NaN, RamGb = double.NaN, TempC = double.NaN;
    }

    sealed class ReqPoint
    {
        public DateTime T;
        public double Decode, Prefill, Acc;
        public long Gen, Prompt;
        public int Count;
    }

    sealed class History
    {
        public readonly List<Sample> Samples = new List<Sample>();
        public readonly List<ReqPoint> Requests = new List<ReqPoint>();
        static readonly TimeSpan Keep = TimeSpan.FromMinutes(125);

        public void Add(Sample s)
        {
            Samples.Add(s);
            int drop = 0;
            while (drop < Samples.Count && Samples[drop].T < s.T - Keep) drop++;
            if (drop > 0) Samples.RemoveRange(0, drop);
        }

        public void AddRequest(ReqPoint r)
        {
            Requests.Add(r);
            if (Requests.Count > 5000) Requests.RemoveRange(0, Requests.Count - 5000);
        }

        public Sample LastFresh
        {
            get
            {
                if (Samples.Count == 0) return null;
                var s = Samples[Samples.Count - 1];
                return (DateTime.Now - s.T).TotalSeconds < 8 ? s : null;
            }
        }

        public ReqPoint LastRequest { get { return Requests.Count > 0 ? Requests[Requests.Count - 1] : null; } }

        // Index of the first sample at or after t (binary search).
        public int SampleIndex(DateTime t)
        {
            int lo = 0, hi = Samples.Count;
            while (lo < hi) { int mid = (lo + hi) / 2; if (Samples[mid].T < t) lo = mid + 1; else hi = mid; }
            return lo;
        }

        // acc = NaN when none of the requests had drafts (llama.cpp without a draft model).
        public void Averages(int n, out double decode, out double acc, out int count)
        {
            decode = 0; acc = 0; count = 0;
            int nAcc = 0;
            for (int i = Requests.Count - 1; i >= 0 && count < n; i--, count++)
            {
                decode += Requests[i].Decode;
                if (!double.IsNaN(Requests[i].Acc)) { acc += Requests[i].Acc; nAcc++; }
            }
            if (count > 0) decode /= count;
            acc = nAcc > 0 ? acc / nAcc : double.NaN;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // GPU utilisation / VRAM from the Windows performance counters "GPU Engine" and "GPU Process Memory".
    // The XTX adapter is identified by the LUID of the server's own counter instances (the LUID changes on reboot).
    // ---------------------------------------------------------------------------------------------------------------
    sealed class GpuReading
    {
        public double ServerPct = double.NaN, OtherPct = double.NaN, ServerGb = double.NaN, OtherGb = double.NaN, TempC = double.NaN;
        // Server's shared (system RAM) GPU memory on its adapter: grows by what WDDM moves out of a full VRAM.
        public double ServerSharedGb = double.NaN;
        // Server's WDDM budget / VRAM usage on its adapter (ProcVram): usage > budget = spill.
        public double ServerBudgetMiB = double.NaN, ServerUsageMiB = double.NaN;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // WDDM budget / usage of another process on one adapter (D3DKMTQueryVideoMemoryInfo with hProcess). Usage over
    // budget = memory WDDM keeps in system RAM because the VRAM is full: the same numbers as the engine's /metrics
    // (qwen4_vram_spill_mib), for llama-server, which reports none.
    // ---------------------------------------------------------------------------------------------------------------
    static class ProcVram
    {
        [StructLayout(LayoutKind.Sequential)] struct KLuid { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)] struct AdapterInfo { public uint hAdapter; public KLuid Luid; public uint NumOfSources; public int bPrecisePresentRegionsPreferred; }
        [StructLayout(LayoutKind.Sequential)] struct EnumAdapters2 { public uint NumAdapters; public IntPtr pAdapters; }
        [StructLayout(LayoutKind.Sequential)]
        struct QueryVideoMemoryInfo
        {
            public IntPtr hProcess; public uint hAdapter; public int MemorySegmentGroup; // 0 = local (VRAM)
            public ulong Budget, CurrentUsage, CurrentReservation, AvailableForReservation;
            public uint PhysicalAdapterIndex;
        }
        [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 e);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryVideoMemoryInfo(ref QueryVideoMemoryInfo q);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint h);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        const uint PROCESS_QUERY_INFORMATION = 0x0400, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        // luid in the perf-counter format "luid_0x<high>_0x<low>". false (NaN) if unknown.
        public static bool Query(int pid, string luid, out double budgetMiB, out double usageMiB)
        {
            budgetMiB = usageMiB = double.NaN;
            if (pid <= 0 || string.IsNullOrEmpty(luid)) return false;
            IntPtr hp = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hp == IntPtr.Zero) return false;
            var e = new EnumAdapters2();
            try
            {
                if (D3DKMTEnumAdapters2(ref e) != 0 || e.NumAdapters == 0) return false;
                int isz = Marshal.SizeOf(typeof(AdapterInfo));
                e.pAdapters = Marshal.AllocHGlobal(isz * (int)e.NumAdapters);
                if (D3DKMTEnumAdapters2(ref e) != 0) return false;
                bool ok = false;
                for (int i = 0; i < e.NumAdapters; i++)
                {
                    var a = (AdapterInfo)Marshal.PtrToStructure(e.pAdapters + i * isz, typeof(AdapterInfo));
                    string key = string.Format("luid_0x{0:x8}_0x{1:x8}", a.Luid.High, a.Luid.Low);
                    if (!ok && string.Equals(key, luid, StringComparison.OrdinalIgnoreCase))
                    {
                        var q = new QueryVideoMemoryInfo { hProcess = hp, hAdapter = a.hAdapter, MemorySegmentGroup = 0 };
                        if (D3DKMTQueryVideoMemoryInfo(ref q) == 0) { budgetMiB = q.Budget / 1048576.0; usageMiB = q.CurrentUsage / 1048576.0; ok = true; }
                    }
                    uint h = a.hAdapter;
                    D3DKMTCloseAdapter(ref h);
                }
                return ok;
            }
            catch { return false; }
            finally
            {
                if (e.pAdapters != IntPtr.Zero) Marshal.FreeHGlobal(e.pAdapters);
                CloseHandle(hp);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // GPU temperature via D3DKMTQueryAdapterInfo(KMTQAITYPE_ADAPTERPERFDATA) — the WDDM 2.4+ interface Task Manager uses
    // (driver reports deci-°C). Adapter = the LUID the GpuSampler found for the server; without a server the adapter
    // named like the selected HIP device (PreferName), else the first "Radeon" (an eGPU may be unplugged → NaN,
    // re-enumerated every 10 s).
    // ---------------------------------------------------------------------------------------------------------------
    sealed class GpuTemp
    {
        [StructLayout(LayoutKind.Sequential)] struct KLuid { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)] struct AdapterInfo { public uint hAdapter; public KLuid Luid; public uint NumOfSources; public int bPrecisePresentRegionsPreferred; }
        [StructLayout(LayoutKind.Sequential)] struct EnumAdapters2 { public uint NumAdapters; public IntPtr pAdapters; }
        [StructLayout(LayoutKind.Sequential)] struct QueryAdapterInfo { public uint hAdapter; public int Type; public IntPtr pData; public uint Size; }
        [StructLayout(LayoutKind.Sequential)]
        struct AdapterPerfData
        {
            public uint PhysicalAdapterIndex;
            public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PCIEBandwidth;
            public uint FanRPM, Power, Temperature;
            public byte PowerStateOverride;
        }
        [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 e);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo q);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint h);
        const int KMTQAITYPE_ADAPTERREGISTRYINFO = 8, KMTQAITYPE_ADAPTERPERFDATA = 62;

        uint hAdapter;         // open handle of the chosen adapter, 0 = none
        string lastWant;       // LUID requested by the caller at the last (re)open
        string lastPrefer;     // adapter name preferred at the last (re)open
        public volatile string PreferName; // name of the selected HIP device (e.g. "AMD Radeon RX 7900 XTX"), from GpuProbe
        public volatile string OpenLuid;   // LUID of the adapter currently open, "luid_0x..._0x..."
        DateTime nextEnum = DateTime.MinValue;

        // Called from the GPU sampling task only (not thread-safe).
        public double Read(string wantLuid)
        {
            try
            {
                string prefer = PreferName;
                if (!string.Equals(wantLuid, lastWant, StringComparison.OrdinalIgnoreCase) || !string.Equals(prefer, lastPrefer, StringComparison.Ordinal))
                {
                    lastWant = wantLuid; lastPrefer = prefer; Close(); nextEnum = DateTime.MinValue;
                }
                if (hAdapter == 0)
                {
                    if (DateTime.Now < nextEnum) return double.NaN;
                    nextEnum = DateTime.Now.AddSeconds(10);
                    Open(wantLuid);
                    if (hAdapter == 0) return double.NaN;
                }
                double t = QueryTemp(hAdapter);
                if (double.IsNaN(t)) Close(); // adapter gone (eGPU unplugged, driver reset) → re-enumerate later
                return t;
            }
            catch { return double.NaN; }
        }

        static double QueryTemp(uint h)
        {
            int size = Marshal.SizeOf(typeof(AdapterPerfData));
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(new AdapterPerfData(), p, false);
                var q = new QueryAdapterInfo { hAdapter = h, Type = KMTQAITYPE_ADAPTERPERFDATA, pData = p, Size = (uint)size };
                if (D3DKMTQueryAdapterInfo(ref q) != 0) return double.NaN;
                var d = (AdapterPerfData)Marshal.PtrToStructure(p, typeof(AdapterPerfData));
                return d.Temperature > 0 && d.Temperature < 2000 ? d.Temperature / 10.0 : double.NaN;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        static string AdapterName(uint h)
        {
            const int size = 4 * 260 * 2; // D3DKMT_ADAPTERREGISTRYINFO: 4 × WCHAR[MAX_PATH], AdapterString first
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                var q = new QueryAdapterInfo { hAdapter = h, Type = KMTQAITYPE_ADAPTERREGISTRYINFO, pData = p, Size = size };
                return D3DKMTQueryAdapterInfo(ref q) == 0 ? Marshal.PtrToStringUni(p) : "";
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        void Open(string wantLuid)
        {
            var e = new EnumAdapters2();
            if (D3DKMTEnumAdapters2(ref e) != 0 || e.NumAdapters == 0) return; // first call: adapter count
            int isz = Marshal.SizeOf(typeof(AdapterInfo));
            e.pAdapters = Marshal.AllocHGlobal(isz * (int)e.NumAdapters);
            try
            {
                if (D3DKMTEnumAdapters2(ref e) != 0) return;
                var all = new AdapterInfo[e.NumAdapters];
                var keys = new string[e.NumAdapters];
                int byLuid = -1, byPrefer = -1, byName = -1;
                string prefer = lastPrefer;
                for (int i = 0; i < all.Length; i++)
                {
                    all[i] = (AdapterInfo)Marshal.PtrToStructure(e.pAdapters + i * isz, typeof(AdapterInfo));
                    keys[i] = string.Format("luid_0x{0:x8}_0x{1:x8}", all[i].Luid.High, all[i].Luid.Low);
                    if (byLuid < 0 && wantLuid != null && string.Equals(wantLuid, keys[i], StringComparison.OrdinalIgnoreCase)) byLuid = i;
                    string name = AdapterName(all[i].hAdapter);
                    if (byPrefer < 0 && !string.IsNullOrEmpty(prefer) && string.Equals(name.Trim(), prefer.Trim(), StringComparison.OrdinalIgnoreCase)) byPrefer = i;
                    if (byName < 0 && name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0) byName = i;
                }
                // The sampler's LUID can be stale (server stopped, eGPU re-plugged) → fall back to the selected GPU's
                // name, then to the first Radeon (with an iGPU that may be the wrong one; PreferName avoids that).
                int pick = byLuid >= 0 ? byLuid : byPrefer >= 0 ? byPrefer : byName;
                OpenLuid = pick >= 0 ? keys[pick] : null;
                for (int i = 0; i < all.Length; i++)
                {
                    if (i == pick) hAdapter = all[i].hAdapter;
                    else { uint h = all[i].hAdapter; D3DKMTCloseAdapter(ref h); }
                }
            }
            finally { Marshal.FreeHGlobal(e.pAdapters); }
        }

        void Close()
        {
            if (hAdapter != 0) { uint h = hAdapter; D3DKMTCloseAdapter(ref h); }
            hAdapter = 0;
            OpenLuid = null;
        }
    }

    sealed class GpuSampler
    {
        const double GiB = 1024.0 * 1024 * 1024;
        readonly object gate = new object();
        PerformanceCounterCategory engCat, memCat;
        Dictionary<string, CounterSample> prev = new Dictionary<string, CounterSample>(StringComparer.OrdinalIgnoreCase);
        public volatile string Luid; // e.g. "luid_0x00000000_0x00017759"
        int luidPid;

        public GpuReading Read(int pid)
        {
            lock (gate)
            {
                var r = new GpuReading();
                try
                {
                    if (engCat == null) engCat = new PerformanceCounterCategory("GPU Engine");
                    if (memCat == null) memCat = new PerformanceCounterCategory("GPU Process Memory");
                    string pidTag = "pid_" + pid + "_";
                    var util = engCat.ReadCategory()["Utilization Percentage"];
                    if (util == null) return r;
                    var ded = memCat.ReadCategory()["Dedicated Usage"];
                    // The HIP runtime opens every AMD adapter, so the server has counter instances on the iGPU too (with
                    // 0 bytes). The server's GPU = the adapter where it holds the most dedicated memory (> 256 MiB, i.e.
                    // once the weight upload has started); until then the first instance found is a provisional guess.
                    if (pid > 0 && luidPid != pid)
                    {
                        string best = null; long bestBytes = 0;
                        if (ded != null)
                            foreach (InstanceData d in ded.Values)
                            {
                                string k = d.InstanceName;
                                if (!k.StartsWith(pidTag, StringComparison.OrdinalIgnoreCase) || d.RawValue <= bestBytes) continue;
                                string l = LuidOf(k);
                                if (l != null) { best = l; bestBytes = d.RawValue; }
                            }
                        if (best != null && bestBytes > 256L * 1024 * 1024) { Luid = best; luidPid = pid; }
                        else if (best != null) Luid = best;
                        else if (Luid == null)
                            foreach (string k in util.Keys)
                                if (k.StartsWith(pidTag, StringComparison.OrdinalIgnoreCase) && LuidOf(k) != null) { Luid = LuidOf(k); break; }
                    }
                    string luid = Luid;
                    if (luid == null) return r;

                    var cur = new Dictionary<string, CounterSample>(StringComparer.OrdinalIgnoreCase);
                    var other = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    double srv = 0;
                    bool have = false;
                    foreach (InstanceData d in util.Values)
                    {
                        string k = d.InstanceName;
                        if (k.IndexOf(luid, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var smp = d.Sample;
                        cur[k] = smp;
                        CounterSample p0;
                        if (!prev.TryGetValue(k, out p0)) continue;
                        double v;
                        try { v = CounterSample.Calculate(p0, smp); } catch { continue; }
                        if (double.IsNaN(v) || double.IsInfinity(v) || v < 0) continue;
                        have = true;
                        int e = k.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
                        string engine = e >= 0 ? k.Substring(e) : k;
                        if (pid > 0 && k.StartsWith(pidTag, StringComparison.OrdinalIgnoreCase)) srv = Math.Max(srv, v);
                        else { double x; other.TryGetValue(engine, out x); other[engine] = x + v; }
                    }
                    prev = cur;
                    if (have)
                    {
                        double mo = 0;
                        foreach (var v in other.Values) mo = Math.Max(mo, v);
                        r.OtherPct = Math.Min(100, mo);
                        if (pid > 0) r.ServerPct = Math.Min(100, srv);
                    }

                    if (ded != null)
                    {
                        long sb = 0, ob = 0;
                        foreach (InstanceData d in ded.Values)
                        {
                            string k = d.InstanceName;
                            if (k.IndexOf(luid, StringComparison.OrdinalIgnoreCase) < 0) continue;
                            if (pid > 0 && k.StartsWith(pidTag, StringComparison.OrdinalIgnoreCase)) sb += d.RawValue; else ob += d.RawValue;
                        }
                        r.OtherGb = ob / GiB;
                        if (pid > 0) r.ServerGb = sb / GiB;
                    }
                    var shared = pid > 0 ? memCat.ReadCategory()["Shared Usage"] : null;
                    if (shared != null)
                    {
                        long sh = 0;
                        foreach (InstanceData d in shared.Values)
                        {
                            string k = d.InstanceName;
                            if (k.IndexOf(luid, StringComparison.OrdinalIgnoreCase) >= 0 && k.StartsWith(pidTag, StringComparison.OrdinalIgnoreCase)) sh += d.RawValue;
                        }
                        r.ServerSharedGb = sh / GiB;
                    }
                    if (pid > 0) ProcVram.Query(pid, luid, out r.ServerBudgetMiB, out r.ServerUsageMiB);
                }
                catch { }
                return r;
            }
        }

        // Other processes' dedicated memory on the server's adapter in MiB, one entry per process name, largest first.
        public List<KeyValuePair<string, double>> TopOthers(int pid)
        {
            var res = new List<KeyValuePair<string, double>>();
            lock (gate)
            {
                try
                {
                    string luid = Luid;
                    if (luid == null) return res;
                    if (memCat == null) memCat = new PerformanceCounterCategory("GPU Process Memory");
                    var ded = memCat.ReadCategory()["Dedicated Usage"];
                    if (ded == null) return res;
                    string pidTag = "pid_" + pid + "_";
                    var byName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    foreach (InstanceData d in ded.Values)
                    {
                        string k = d.InstanceName;
                        if (k.IndexOf(luid, StringComparison.OrdinalIgnoreCase) < 0 || k.StartsWith(pidTag, StringComparison.OrdinalIgnoreCase)) continue;
                        if (d.RawValue < 16L * 1024 * 1024 || !k.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) continue;
                        int e = k.IndexOf('_', 4), other;
                        if (e < 0 || !int.TryParse(k.Substring(4, e - 4), out other)) continue;
                        string name;
                        try { using (var pr = Process.GetProcessById(other)) name = pr.ProcessName; } catch { continue; }
                        double x;
                        byName.TryGetValue(name, out x);
                        byName[name] = x + d.RawValue / 1048576.0;
                    }
                    res.AddRange(byName);
                    res.Sort((a, b) => b.Value.CompareTo(a.Value));
                }
                catch { }
            }
            return res;
        }

        static string LuidOf(string instance)
        {
            int a = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase), b = instance.IndexOf("_phys", StringComparison.OrdinalIgnoreCase);
            return a >= 0 && b > a ? instance.Substring(a, b - a) : null;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Which display adapter shows the desktop (EnumDisplayDevices: one entry per adapter output, DeviceString = adapter
    // name). Used for the "VRAM full" hint: if the server's GPU drives the desktop and another GPU exists, moving the
    // monitor cable frees the desktop's VRAM (dwm) on the server's GPU.
    // ---------------------------------------------------------------------------------------------------------------
    static class DisplayInfo
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DisplayDevice
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string device, uint devNum, ref DisplayDevice dd, uint flags);
        const int AttachedToDesktop = 1;

        public static void Query(string gpuName, out bool desktopOnGpu, out List<string> otherGpus)
        {
            desktopOnGpu = false;
            otherGpus = new List<string>();
            try
            {
                for (uint i = 0; i < 64; i++)
                {
                    var dd = new DisplayDevice();
                    dd.cb = Marshal.SizeOf(typeof(DisplayDevice));
                    if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                    string n = (dd.DeviceString ?? "").Trim();
                    if (n.Length == 0 || n.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Remote", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!string.IsNullOrEmpty(gpuName) && string.Equals(n, gpuName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        if ((dd.StateFlags & AttachedToDesktop) != 0) desktopOnGpu = true;
                    }
                    else if (!otherGpus.Contains(n)) otherGpus.Add(n);
                }
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Tray application
    // ---------------------------------------------------------------------------------------------------------------
    sealed class TrayContext : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "Tokenkessel";
        const string OldRunValue = "Qwen4EngineTray"; // autostart entry of Qwen4Tray.exe (name before the rename)

        public Settings Cfg { get; private set; }
        public readonly History Hist = new History();
        readonly GpuSampler gpu = new GpuSampler();
        readonly GpuTemp gpuTemp = new GpuTemp(); // used only inside the gpuBusy-guarded sampling task
        readonly NotifyIcon icon;
        readonly ContextMenuStrip menu;
        readonly System.Windows.Forms.Timer timer;
        readonly Dictionary<ServerState, Icon> icons = new Dictionary<ServerState, Icon>();
        readonly Icon busyIcon;
        Icon shownIcon;
        readonly Control invoker; // created on the UI thread; marshals callbacks from worker threads
        readonly object logLock = new object();
        readonly LinkedList<string> logTail = new LinkedList<string>();
        StreamWriter logWriter;
        ToolStripMenuItem miStart, miStop, miRestart, miAutostart, miAutoload, miMtp, miMini, miLang, miBackend;
        StatusForm statusForm;
        MiniForm mini;
        SettingsForm settingsForm;
        Process proc;
        int pollBusy, gpuBusy, tick, healthFails;
        bool userStopped;
        double baseReq = -1, baseGen, basePrompt;
        TimeSpan lastCpu;
        DateTime lastCpuAt;
        int lastCpuPid;

        public ServerState State { get; private set; }
        public string StateDetail { get; private set; }
        public DateTime StartedAt { get; private set; }
        public double LoadSeconds { get; private set; }
        public Dictionary<string, object> Health { get; private set; }
        public Dictionary<string, double> Metrics { get; private set; }
        public double VramTotalGb { get; private set; }
        public HipDevice ActiveGpu { get; private set; }     // HIP device the server was started on (null = unknown)
        // VRAM spill (server /metrics qwen4_vram_spill_mib, Windows only): WDDM placed part of the server's GPU memory in
        // system RAM because the GPU is full → ~10 % slower decode. VramHint = what to do about it (null = no spill).
        public const double SpillWarnMiB = 64;
        public string VramHint { get; private set; }
        public double VramSpillMiB { get; private set; }
        int spillHits;
        bool spillWarned;
        DateTime nextHintAt;
        public string ActiveModel { get; private set; }      // GGUF file the server was started with
        public string ActiveCmd { get; private set; }        // command line of the running server (incl. --device)
        int activeBackend;                                   // backend of the running server (index in Settings.Backends)
        bool activeLlama { get { return activeBackend == 1; } }
        // Backend shown in the UI: the running server's, else the configured one.
        public int BackendMode { get { return Pid > 0 ? activeBackend : Cfg.BackendIndex; } }
        public bool LlamaMode { get { return BackendMode == 1; } }
        public bool KraterMode { get { return BackendMode == 2; } }
        public string Label { get { return Settings.BackendName(BackendMode); } }
        // Krater: basalt.exe (Pid) starts Python, which starts the engine process that holds the GPU and the model.
        volatile int kraterEnginePid;
        public int GpuPid { get { int pid = Pid, e = kraterEnginePid; return pid > 0 && activeBackend == 2 && e > 0 ? e : pid; } }
        string kraterError; // last "error:" line while loading (UI thread)
        // llama.cpp has no per-request /metrics like the engine: requests come from its timing lines in the server output
        // (llReq etc. on the UI thread only; the prompt line is held under llLock until its "eval time" line arrives).
        readonly object llLock = new object();
        double llPromptMs = double.NaN, llAccPending = double.NaN;
        long llPromptTok, llReq, llGen, llPrompt;
        public string LogFile { get { return Path.Combine(Cfg.RunDir, "server.log"); } }
        public int Pid { get { try { return proc != null && !proc.HasExited ? proc.Id : 0; } catch { return 0; } } }
        public long ServerRamBytes { get { try { if (GpuPid != Pid) using (var ep = Process.GetProcessById(GpuPid)) return ep.WorkingSet64; if (proc == null || proc.HasExited) return 0; proc.Refresh(); return proc.WorkingSet64; } catch { return 0; } } }
        // App icon (Tokenkessel.ico, embedded by build-tray.ps1) for windows; the tray keeps the coloured state icons.
        static Icon appIcon;
        public Icon WindowIcon
        {
            get
            {
                if (appIcon == null)
                    try
                    {
                        using (var s = typeof(TrayContext).Assembly.GetManifestResourceStream("Tokenkessel.ico"))
                            if (s != null) appIcon = new Icon(s);
                    }
                    catch { }
                return appIcon ?? icons[ServerState.Ready];
            }
        }

        public TrayContext()
        {
            MigrateAutostart();
            Cfg = Settings.Load();
            L.Apply(Cfg.Language);
            Pal.Apply(Cfg.Theme);
            VramTotalGb = 24533 / 1024.0; // RX 7900 XTX usable VRAM; replaced by the server's numbers once known
            invoker = new Control();
            var forceHandle = invoker.Handle; // create the window handle now, on the UI thread
            icons[ServerState.Ready] = MakeIcon(Pal.GoodColor);
            icons[ServerState.Starting] = MakeIcon(Color.FromArgb(230, 162, 0));
            icons[ServerState.Error] = MakeIcon(Color.FromArgb(207, 34, 46));
            icons[ServerState.Stopped] = MakeIcon(Color.FromArgb(110, 118, 129));
            busyIcon = MakeIcon(Color.FromArgb(0x33, 0x8c, 0xed));

            menu = new ContextMenuStrip { Renderer = new MenuRenderer() };
            menu.Opening += delegate { UpdateMenu(); };
            BuildMenu();

            icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
            icon.DoubleClick += delegate { ShowStatus(); };
            icon.BalloonTipClicked += delegate { if (VramHint != null) ShowStatus(); };
            icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowStatus(); };

            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += delegate { Poll(); };
            timer.Start();

            SetState(ServerState.Stopped, "");
            if (Cfg.ShowMini) UpdateMini();
            if (Cfg.AutoStartServer) StartServer();
            else Task.Run(() =>
            {
                // Name of the selected GPU for the temperature/VRAM display before any server runs.
                string err;
                var d = GpuProbe.Pick(GpuProbe.List(out err), Cfg.Gpu, Cfg.Llama);
                if (d != null) gpuTemp.PreferName = d.Name;
            });
        }

        // (Re)creates the tray menu in the current language.
        void BuildMenu()
        {
            menu.Items.Clear();
            var miStatus = new ToolStripMenuItem(L.T("Status anzeigen…", "Show status…"), null, delegate { ShowStatus(); });
            miStatus.Font = new Font(miStatus.Font, FontStyle.Bold);
            menu.Items.Add(miStatus);
            miMini = new ToolStripMenuItem(L.T("Mini-Anzeige auf dem Desktop", "Desktop mini widget"), null, delegate { SetMiniVisible(!Cfg.ShowMini); });
            menu.Items.Add(miMini);
            menu.Items.Add(new ToolStripSeparator());
            miStart = new ToolStripMenuItem(L.T("Server starten", "Start server"), null, delegate { StartServer(); });
            miStop = new ToolStripMenuItem(L.T("Server stoppen", "Stop server"), null, delegate { StopServer(true); });
            miRestart = new ToolStripMenuItem(L.T("Server neu starten", "Restart server"), null, delegate { RestartServer(); });
            menu.Items.Add(miStart); menu.Items.Add(miStop); menu.Items.Add(miRestart);
            miMtp = new ToolStripMenuItem(L.T("MTP (Spekulatives Decoding)", "MTP (speculative decoding)"));
            string[] mtpNames = { L.T("Aus (0)", "Off (0)"), L.T("1 (empfohlen)", "1 (recommended)"), "2", "3" };
            for (int i = 0; i <= 3; i++)
            {
                int m = i;
                miMtp.DropDownItems.Add(new ToolStripMenuItem(mtpNames[i], null, delegate { SetMtp(m); }));
            }
            menu.Items.Add(miMtp);
            miBackend = new ToolStripMenuItem("Backend");
            miBackend.DropDownItems.Add(new ToolStripMenuItem(L.T("Qwen4 Engine (eigene HIP-Engine)", "Qwen4 Engine (own HIP engine)"), null, delegate { SetBackend("engine"); }));
            miBackend.DropDownItems.Add(new ToolStripMenuItem(L.T("llama.cpp (llama-server, andere Modelle)", "llama.cpp (llama-server, other models)"), null, delegate { SetBackend("llama"); }));
            miBackend.DropDownItems.Add(new ToolStripMenuItem(L.T("Krater (Test, eigenes Modellformat)", "Krater (experimental, own model format)"), null, delegate { SetBackend("krater"); }));
            menu.Items.Add(miBackend);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(L.T("Einstellungen…", "Settings…"), null, delegate { ShowSettings(); }));
            // Language switch: label in both languages so it can be found in either.
            miLang = new ToolStripMenuItem("Sprache / Language");
            foreach (var lang in new[] { new[] { "auto", L.T("Automatisch (Windows-Sprache)", "Automatic (Windows language)") },
                                         new[] { "de", "Deutsch" }, new[] { "en", "English" } })
            {
                string code = lang[0];
                miLang.DropDownItems.Add(new ToolStripMenuItem(lang[1], null, delegate { SetLanguage(code); }) { Tag = code });
            }
            menu.Items.Add(miLang);
            menu.Items.Add(new ToolStripMenuItem(L.T("API-URL kopieren", "Copy API URL"), null, delegate { CopyUrl(); }));
            menu.Items.Add(new ToolStripMenuItem(L.T("Server-Log öffnen", "Open server log"), null, delegate { OpenLog(); }));
            menu.Items.Add(new ToolStripMenuItem(L.T("Selbsttest && Benchmark …", "Self-test && benchmark …"), null, delegate { RunBenchmark(); }));
            menu.Items.Add(new ToolStripSeparator());
            miAutoload = new ToolStripMenuItem(L.T("Server beim Start automatisch laden", "Load server on startup"), null, delegate { ToggleAutoload(); });
            miAutostart = new ToolStripMenuItem(L.T("Mit Windows starten", "Start with Windows"), null, delegate { SetAutostart(!IsAutostart()); });
            menu.Items.Add(miAutoload); menu.Items.Add(miAutostart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(L.T("Beenden", "Exit"), null, delegate { ExitApp(); }));
        }

        // ----------------------------------------------------------------------------------------------- server control
        public void StartServer()
        {
            if ((proc != null && !proc.HasExited) || probing) return;
            userStopped = false;
            if (!File.Exists(Cfg.RunExe))
            {
                Fail(L.T("Server-Programm fehlt: ", "Server program missing: ") + Cfg.RunExe +
                     (Cfg.Llama ? L.T(" (llama.cpp-Release von github.com/ggml-org/llama.cpp entpacken, Einstellungen → Server-Programm)",
                                      " (unpack a llama.cpp release from github.com/ggml-org/llama.cpp, Settings → Server program)") : ""));
                return;
            }
            if (Cfg.Krater && !File.Exists(Cfg.KraterPython))
            {
                Fail(L.T("Kraters Python-Umgebung fehlt: ", "Krater's Python environment is missing: ") + Cfg.KraterPython);
                return;
            }
            string modelErr; int modelCount;
            string model = ModelPath.Resolve(Cfg.RunModel, out modelErr, out modelCount, Cfg.ModelExt);
            if (model == null) { Fail(L.T("Modell nicht gefunden: ", "Model not found: ") + Cfg.RunModel + " (" + modelErr + ")"); return; }

            // GPU: list the HIP devices (child process, ~1 s) off the UI thread, then start on the UI thread.
            probing = true;
            StartedAt = DateTime.Now;
            SetState(ServerState.Starting, L.T("GPU wird gesucht …", "Looking for the GPU …"));
            string exe = Cfg.RunExe;
            bool vulkan = Cfg.Llama && VkProbe.IsVulkanBuild(exe) && !VkProbe.HasDeviceArg(Cfg.LlamaArgs);
            Task.Run(() =>
            {
                string e, ve = null;
                var list = GpuProbe.List(out e);
                var vk = vulkan ? VkProbe.List(exe, out ve) : null;
                BeginInvokeUi(delegate
                {
                    probing = false;
                    if (userStopped || (proc != null && !proc.HasExited)) return; // stopped (or started) meanwhile
                    StartServerOn(list, e, model, modelCount, vulkan, vk, ve);
                });
            });
        }

        bool probing; // GPU probe of StartServer running

        void StartServerOn(List<HipDevice> devs, string gpuErr, string model, int modelCount,
                           bool vulkan, List<VkDevice> vkDevs, string vkErr)
        {
            HipDevice dev = null;
            if (vulkan && (devs == null || devs.Count == 0)) devs = null; // Vulkan: any GPU (NVIDIA/Intel) will do
            if (devs != null)
            {
                if (devs.Count == 0)
                {
                    Fail(L.T("Keine AMD-GPU gefunden (eGPU nicht angesteckt oder AMD-Treiber fehlt).",
                             "No AMD GPU found (eGPU not plugged in or AMD driver missing)."));
                    return;
                }
                dev = GpuProbe.Pick(devs, Cfg.Gpu, Cfg.Llama);
                string names = GpuProbe.Describe(devs);
                if (dev == null && Settings.IsAutoGpu(Cfg.Gpu))
                {
                    Fail(L.T("Keine unterstützte GPU (gfx1100: RX 7900 XTX/XT/GRE, PRO W7800/W7900) gefunden. Vorhanden: ",
                             "No supported GPU (gfx1100: RX 7900 XTX/XT/GRE, PRO W7800/W7900) found. Available: ") + names);
                    return;
                }
                if (dev == null)
                {
                    Fail(L.T("GPU " + Cfg.Gpu + " nicht gefunden. Vorhanden: ", "GPU " + Cfg.Gpu + " not found. Available: ") + names +
                         L.T(" (Einstellungen → GPU)", " (Settings → GPU)"));
                    return;
                }
                if (!dev.Supported && !Cfg.Llama) // llama.cpp runs on other GPUs too
                {
                    Fail(L.T("GPU " + dev.Label + " wird nicht unterstützt – die Engine braucht gfx1100 (Einstellungen → GPU).",
                             "GPU " + dev.Label + " is not supported – the engine needs gfx1100 (Settings → GPU)."));
                    return;
                }
                gpuTemp.PreferName = dev.Name;
            }
            foreach (var name in new[] { "llama-server", "qwen4_hip_server", "basalt" })
            {
                var others = Process.GetProcessesByName(name);
                if (others.Length > 0)
                {
                    Fail(name + L.T(" läuft bereits (PID " + others[0].Id + ") und belegt die GPU. Bitte zuerst beenden.",
                                    " is already running (PID " + others[0].Id + ") and occupies the GPU. Please stop it first."));
                    return;
                }
            }
            UnloadOllamaModel();

            OpenLogWriter();
            bool llama = Cfg.Llama, krater = Cfg.Krater;
            Log("==== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " Start " +
                (krater ? "(Krater" : llama ? "(llama.cpp" : "(MTP " + Cfg.Mtp) + ", ctx " + Cfg.Ctx + ", Port " + Cfg.Port + ")");
            Log("[tray] model: " + model + (modelCount > 1 ? " (" + modelCount + " models in " + Cfg.RunModel + ", using the first)" : ""));
            Cfg.VisionForceCpu = llama && visionFallbackSig != null && visionFallbackSig == Cfg.SignatureNoForce();
            llamaVisionGpu = llama && Cfg.LlamaMmproj() != null && Cfg.LlamaVisionOnGpu;
            visionFitHits = 0;
            if (llama && Cfg.LlamaMmproj() != null)
                Log("[tray] vision: " + Path.GetFileName(Cfg.LlamaMmproj()) + (Cfg.LlamaVisionOnGpu ? " on the GPU (moved to the CPU if the VRAM is full)"
                    : Cfg.VisionForceCpu ? " on the CPU (the VRAM was full with it on the GPU at the last start)" : " on the CPU"));
            string args = Cfg.BuildArgs();
            VkDevice vkDev = null;
            if (vulkan)
            {
                vkDev = VkProbe.Match(vkDevs, devs, dev);
                if (vkDev != null)
                {
                    args += " --device " + vkDev.Id + (VkProbe.HasDraftModel(Cfg.LlamaArgs) ? " -devd " + vkDev.Id : "");
                    Log("[tray] Vulkan device " + vkDev.Id + ": " + vkDev.Name + " (" + vkDev.TotalMiB + " MiB) → --device " + vkDev.Id);
                    if (dev == null) { gpuTemp.PreferName = vkDev.Name; VramTotalGb = vkDev.TotalMiB / 1024.0; }
                }
                else Log("[tray] Vulkan device list unavailable (" + (vkErr ?? "no devices") + "); llama.cpp picks the devices itself");
            }
            var psi = new ProcessStartInfo(Cfg.RunExe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(Cfg.RunExe)
            };
            if (Cfg.Llama)
            {
                // The win-rocm build of llama.cpp ships the HIP runtime but not hipBLAS/rocBLAS; without them ggml-hip.dll
                // fails to load and llama.cpp silently runs on the CPU. The package puts them into <llama.cpp>\rocm\bin.
                string rocm = Path.Combine(Path.GetDirectoryName(Cfg.RunExe), "rocm", "bin");
                if (Directory.Exists(rocm))
                {
                    string path = psi.EnvironmentVariables.ContainsKey("PATH") ? psi.EnvironmentVariables["PATH"] : "";
                    psi.EnvironmentVariables["PATH"] = rocm + ";" + path;
                    Log("[tray] PATH += " + rocm);
                }
            }
            if (krater)
            {
                psi.WorkingDirectory = Cfg.KraterRoot;
                string rt = Cfg.KraterRuntime(), path = psi.EnvironmentVariables.ContainsKey("PATH") ? psi.EnvironmentVariables["PATH"] : "";
                string dlls = rt == null ? "" : (Directory.Exists(Path.Combine(rt, "bin")) ? Path.Combine(rt, "bin") : rt) + ";";
                psi.EnvironmentVariables["PATH"] = dlls + Path.GetDirectoryName(Cfg.KraterExe) + ";" + path;
                if (rt != null) psi.EnvironmentVariables["ROCM_PATH"] = rt;
                psi.EnvironmentVariables["PYTHONUTF8"] = "1";
                psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
                Log("[tray] ROCm runtime: " + (rt ?? "not found next to Krater, using PATH"));
            }
            if (dev != null)
            {
                psi.EnvironmentVariables["HIP_VISIBLE_DEVICES"] = dev.Index.ToString(CultureInfo.InvariantCulture);
                Log("[tray] GPU (" + (Settings.IsAutoGpu(Cfg.Gpu) ? "auto" : "setting " + Cfg.Gpu) + "): HIP device " + dev.Label +
                    (dev.Pci.Length > 0 ? ", PCI " + dev.Pci : "") + " → HIP_VISIBLE_DEVICES=" + dev.Index);
            }
            else
            {
                // Probe failed: honour a fixed index anyway, else leave the inherited environment alone.
                if (!Settings.IsAutoGpu(Cfg.Gpu)) psi.EnvironmentVariables["HIP_VISIBLE_DEVICES"] = Cfg.Gpu;
                Log("[tray] GPU list unavailable (" + gpuErr + "); HIP_VISIBLE_DEVICES=" +
                    (psi.EnvironmentVariables.ContainsKey("HIP_VISIBLE_DEVICES") ? psi.EnvironmentVariables["HIP_VISIBLE_DEVICES"] : "(not set)"));
            }
            ActiveGpu = dev;
            ActiveModel = model;
            ActiveCmd = Settings.Quote(Cfg.RunExe) + " " + args;
            activeBackend = Cfg.BackendIndex;
            kraterEnginePid = 0; kraterError = null;
            // llama.cpp reports no VRAM numbers: take the capacity from the HIP device (the engine's /metrics replace it).
            if (dev != null && dev.TotalBytes > 0) VramTotalGb = dev.TotalBytes / 1073741824.0;
            lock (llLock) { llPromptMs = double.NaN; llPromptTok = 0; }
            llAccPending = double.NaN; llReq = 0; llGen = 0; llPrompt = 0;
            try
            {
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.OutputDataReceived += (s, e) => { if (e.Data != null) { Log(e.Data); if (llama) ParseLlamaLine(e.Data, p); else if (krater) ParseKraterLine(e.Data, p); } };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) { Log("[stderr] " + e.Data); if (llama) ParseLlamaLine(e.Data, p); else if (krater) ParseKraterLine(e.Data, p); } };
                p.Exited += OnServerExited;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                proc = p;
                bool noThrottle = Native.DisablePowerThrottling(p);
                bool inJob = Native.KillWithTray(p);
                try { p.PriorityClass = ProcessPriorityClass.High; } catch { }
                Log("[tray] PID " + p.Id + ", power throttling off: " + noThrottle + ", priority High, ends with tray: " + inJob);
                StartedAt = DateTime.Now;
                LoadSeconds = 0;
                Health = null; Metrics = null; healthFails = 0; baseReq = -1;
                VramHint = null; VramSpillMiB = 0; spillHits = 0; spillWarned = false; nextHintAt = DateTime.MinValue;
                llBudgetMiB = double.NaN; llUsageMiB = double.NaN;
                SetState(ServerState.Starting, "");
            }
            catch (Exception ex) { Fail(L.T("Start fehlgeschlagen: ", "Start failed: ") + ex.Message); }
        }

        public void StopServer(bool byUser)
        {
            userStopped = byUser;
            var p = proc;
            if (p != null)
            {
                // Krater: the children go on without basalt.exe, so end the whole tree.
                var tree = activeBackend == 2 ? ProcTree.Descendants(Pid) : new List<int>();
                try { if (!p.HasExited) { p.Kill(); p.WaitForExit(10000); } } catch { }
                foreach (int id in tree)
                    try
                    {
                        using (var c = Process.GetProcessById(id))
                        {
                            try { c.Kill(); } catch { } // already ending
                            c.WaitForExit(10000);       // freeing ~20 GB takes a moment; a restart needs the GPU empty
                        }
                    }
                    catch { } // already gone
                Log("[tray] server stopped" + (tree.Count > 0 ? " (+ " + tree.Count + " child processes)" : ""));
            }
            proc = null;
            Health = null; Metrics = null;
            SetState(ServerState.Stopped, "");
        }

        public void RestartServer() { StopServer(true); Thread.Sleep(1500); StartServer(); }

        void OnServerExited(object sender, EventArgs e)
        {
            int code = 0;
            try { code = ((Process)sender).ExitCode; } catch { }
            if (!ReferenceEquals(sender, proc)) return; // an old, already replaced process
            BeginInvokeUi(delegate
            {
                if (userStopped || proc == null) return;
                proc = null;
                Fail(L.T("Server unerwartet beendet (Exit-Code " + code + "). Details im Server-Log.",
                         "Server exited unexpectedly (exit code " + code + "). See the server log."));
            });
        }

        // Self-test & benchmark (benchmark.ps1, next to the exe in the package or in engine-hip\windows\dist-files) in its own
        // console window, against this tray's running server. Report goes to run\benchmark-<date>.txt.
        void RunBenchmark()
        {
            string title = L.T("Selbsttest & Benchmark", "Self-test & benchmark");
            string script = null;
            foreach (var c in new[] { Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "benchmark.ps1"),
                                      Path.Combine(Cfg.Root, @"engine-hip\windows\dist-files\benchmark.ps1") })
                if (script == null && File.Exists(c)) script = c;
            if (script == null) { MessageBox.Show(L.T("benchmark.ps1 nicht gefunden.", "benchmark.ps1 not found."), title, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (BackendMode != 0)
            {
                MessageBox.Show(L.T("Selbsttest und Benchmark gibt es nur für die Qwen4 Engine (Backend im Tray-Menü umstellen).",
                                    "Self-test and benchmark are only available for the Qwen4 engine (switch the backend in the tray menu)."),
                                title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (State != ServerState.Ready)
            {
                MessageBox.Show(L.T("Bitte zuerst den Server starten und warten, bis er bereit ist (grünes Symbol).",
                                    "Please start the server first and wait until it is ready (green icon)."), title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                string args = "-NoProfile -ExecutionPolicy Bypass -File " + Settings.Quote(script) + " -Port " + Cfg.Port +
                              " -ReportDir " + Settings.Quote(Cfg.RunDir) + " -Pause";
                Process.Start(new ProcessStartInfo("powershell.exe", args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(script) });
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        void UnloadOllamaModel()
        {
            if (string.IsNullOrWhiteSpace(Cfg.OllamaModel)) return;
            try
            {
                var psi = new ProcessStartInfo("ollama", "stop " + Cfg.OllamaModel)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var p = Process.Start(psi)) { p.WaitForExit(15000); }
            }
            catch { /* Ollama not installed / not running */ }
        }

        // ----------------------------------------------------------------------------------------------- polling
        // Every second: /health while loading. Every 2 s: /metrics when ready and a GPU counter sample (own task,
        // so the one-time ~5 s perf-counter warm-up never delays the HTTP polling).
        void Poll()
        {
            tick++;
            UpdateTooltip();
            int pid = Pid;
            bool even = (tick & 1) == 0;
            if (even) SampleGpu(pid);

            bool wantHealth = pid > 0 && State == ServerState.Starting;
            bool wantMetrics = pid > 0 && even && (State == ServerState.Ready || State == ServerState.Error);
            if (!wantHealth && !wantMetrics) return;
            if (Interlocked.CompareExchange(ref pollBusy, 1, 0) != 0) return;
            string baseUrl = Cfg.BaseUrl;
            Task.Run(() =>
            {
                try
                {
                    Dictionary<string, object> h = null;
                    Dictionary<string, double> m = null;
                    if (wantHealth)
                    {
                        var t = Http(baseUrl + "/health", 1500);
                        if (t != null) try { h = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(t); } catch { }
                        BeginInvokeUi(delegate { OnHealth(h); });
                    }
                    else
                    {
                        var t = Http(baseUrl + "/metrics", 2000);
                        m = t == null ? null : ParseMetrics(t);
                        // VRAM spill: build the hint here (perf counters + display enumeration), refreshed every 30 s.
                        string hint = null;
                        double sp;
                        if (m != null && m.TryGetValue("qwen4_vram_spill_mib", out sp) && sp >= SpillWarnMiB && DateTime.Now >= nextHintAt)
                            hint = BuildVramHint(sp, GpuPid);
                        BeginInvokeUi(delegate { OnMetrics(m, hint); });
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref pollBusy, 0); }
            });
        }

        void SampleGpu(int pid)
        {
            if (Interlocked.CompareExchange(ref gpuBusy, 1, 0) != 0) return;
            bool krater = pid > 0 && activeBackend == 2;
            Task.Run(() =>
            {
                GpuReading r = null;
                try
                {
                    if (krater) kraterEnginePid = ProcTree.Largest(ProcTree.Descendants(pid), "basalt");
                    r = gpu.Read(krater && kraterEnginePid > 0 ? kraterEnginePid : pid);
                    r.TempC = gpuTemp.Read(gpu.Luid);
                    // No server seen yet: chart the selected GPU's other processes (adapter found by name).
                    if (gpu.Luid == null && gpuTemp.OpenLuid != null) gpu.Luid = gpuTemp.OpenLuid;
                }
                catch { }
                finally { Interlocked.Exchange(ref gpuBusy, 0); }
                if (r != null) BeginInvokeUi(delegate { AddSample(r, pid); });
            });
        }

        // llama-server with the image encoder in VRAM: if the VRAM is full in the first minute after loading (WDDM moved
        // memory of the server into system RAM: its shared GPU memory grows, normally ~0.3 GB), restart it once with the
        // encoder on the CPU. Remembered for this configuration until the tray restarts or the settings change.
        public DateTime ReadyAt;
        bool llamaVisionGpu;
        int visionFitHits;
        string visionFallbackSig;
        public bool VisionFellBack { get { return activeLlama && Cfg.VisionForceCpu; } }

        void CheckLlamaVisionFit(GpuReading r, int pid)
        {
            if (!activeLlama || !llamaVisionGpu || pid != Pid || State != ServerState.Ready) return;
            if ((DateTime.Now - ReadyAt).TotalSeconds > 60 || double.IsNaN(r.ServerSharedGb) || double.IsNaN(r.ServerGb)) return;
            double spill = r.ServerUsageMiB - r.ServerBudgetMiB;
            bool over;
            if (!double.IsNaN(spill)) over = spill >= SpillWarnMiB;
            else
            {
                // no WDDM numbers: shared GPU memory far above llama-server's usual 0.3-0.5 GB on a nearly full adapter
                bool full = VramTotalGb <= 0 || r.ServerGb + (double.IsNaN(r.OtherGb) ? 0 : r.OtherGb) >= VramTotalGb - 1.5;
                over = full && r.ServerSharedGb >= 0.75;
            }
            if (!over) { visionFitHits = 0; return; }
            if (++visionFitHits < 2) return;
            llamaVisionGpu = false;
            visionFallbackSig = Cfg.SignatureNoForce();
            Log(string.Format(CultureInfo.InvariantCulture, "[tray] VRAM full with the image encoder on the GPU (server uses {0:N0} MiB, WDDM budget {1:N0} MiB," +
                              " shared {2:N2} GB) -> restarting llama-server with the encoder on the CPU", r.ServerUsageMiB, r.ServerBudgetMiB, r.ServerSharedGb));
            icon.ShowBalloonTip(5000, L.T("Bildeingabe auf die CPU verlegt", "Image input moved to the CPU"),
                L.T("Der VRAM war mit dem Bild-Encoder auf der GPU voll. llama.cpp wird mit dem Encoder auf der CPU neu gestartet.",
                    "The VRAM was full with the image encoder on the GPU. llama.cpp restarts with the encoder on the CPU."), ToolTipIcon.Info);
            RestartServer();
        }

        double llBudgetMiB = double.NaN, llUsageMiB = double.NaN;

        void AddSample(GpuReading r, int pid)
        {
            if (pid > 0 && pid == Pid) { llBudgetMiB = r.ServerBudgetMiB; llUsageMiB = r.ServerUsageMiB; }
            CheckLlamaVisionFit(r, pid);
            var now = DateTime.Now;
            var s = new Sample { T = now, GpuSrv = r.ServerPct, GpuOther = r.OtherPct, VramSrv = r.ServerGb, VramOther = r.OtherGb, TempC = r.TempC };
            if (pid > 0 && pid == Pid)
            {
                int work = GpuPid; // the process that does the work (Krater: the engine below basalt.exe and Python)
                Process wp = null;
                try
                {
                    wp = work == pid ? proc : Process.GetProcessById(work);
                    wp.Refresh();
                    var cpu = wp.TotalProcessorTime;
                    if (lastCpuPid == work)
                    {
                        double dt = (now - lastCpuAt).TotalSeconds;
                        if (dt > 0.2) s.Cpu = 100.0 * (cpu - lastCpu).TotalSeconds / dt / Environment.ProcessorCount;
                    }
                    lastCpu = cpu; lastCpuAt = now; lastCpuPid = work;
                    s.RamGb = wp.WorkingSet64 / 1073741824.0;
                }
                catch { }
                finally { if (wp != null && !ReferenceEquals(wp, proc)) wp.Dispose(); }
            }
            Hist.Add(s);
            UpdateIcon();
            UpdateTooltip();
            if (mini != null && !mini.IsDisposed) mini.Invalidate();
        }

        void OnHealth(Dictionary<string, object> h)
        {
            if (proc == null) return;
            if (h != null && h.ContainsKey("status") && (h["status"] as string) == "ok")
            {
                Health = h;
                // Krater answers before the model is loaded ("loaded": false).
                if (activeBackend == 2 && State == ServerState.Starting && !(h.ContainsKey("loaded") && h["loaded"] is bool && (bool)h["loaded"]))
                {
                    // It stays up without a model when loading failed: report that instead of loading forever.
                    if (kraterError != null && h.ContainsKey("loading") && h["loading"] is bool && !(bool)h["loading"])
                    {
                        string why = kraterError;
                        StopServer(true);
                        Fail(L.T("Krater konnte das Modell nicht laden: ", "Krater could not load the model: ") + why);
                    }
                    return;
                }
                if (State == ServerState.Starting)
                {
                    LoadSeconds = (DateTime.Now - StartedAt).TotalSeconds;
                    // Children started before basalt.exe joined the tray's job object: add them, so that they end with the tray too.
                    if (activeBackend == 2)
                        foreach (int id in ProcTree.Descendants(Pid))
                            try { using (var c = Process.GetProcessById(id)) Native.KillWithTray(c); } catch { }
                    ReadyAt = DateTime.Now;
                    SetState(ServerState.Ready, "");
                    icon.ShowBalloonTip(3000, Settings.BackendTitle(BackendMode) + L.T(" bereit", " ready"),
                        "API: " + Cfg.ApiUrl + L.T("  (geladen in ", "  (loaded in ") + LoadSeconds.ToString("0") + " s)", ToolTipIcon.Info);
                }
            }
        }

        void OnMetrics(Dictionary<string, double> m, string hint)
        {
            if (proc == null) return;
            if (m == null)
            {
                if (++healthFails >= 5) SetState(ServerState.Error, L.T("Server antwortet nicht", "Server not responding"));
                return;
            }
            healthFails = 0;
            if (activeBackend != 0)
            {
                // llama-server, Krater: only liveness from /metrics; totals come from their log lines (ParseLlamaLine, ParseKraterLine). Stored
                // under the engine's names so tiles and details show them.
                m["qwen4_requests_total"] = llReq;
                m["qwen4_tokens_generated_total"] = llGen;
                m["qwen4_prompt_tokens_total"] = llPrompt;
                // VRAM spill from the outside (ProcVram), like the engine's own WDDM metrics
                if (!double.IsNaN(llBudgetMiB) && !double.IsNaN(llUsageMiB))
                {
                    m["qwen4_vram_budget_mib"] = llBudgetMiB;
                    m["qwen4_vram_local_mib"] = llUsageMiB;
                    m["qwen4_vram_spill_mib"] = Math.Max(0, llUsageMiB - llBudgetMiB);
                }
                Metrics = m;
                CheckVramSpill(null);
                if (State != ServerState.Ready) SetState(ServerState.Ready, "");
                UpdateTooltip();
                return;
            }
            Metrics = m;
            CheckVramSpill(hint);
            double used = Metric("qwen4_vram_used_mib"), free = Metric("qwen4_vram_free_mib");
            if (used > 0 && free >= 0) VramTotalGb = (used + free) / 1024.0;

            // One history point per finished request (the counters only change when a request completes).
            double req = Metric("qwen4_requests_total"), gen = Metric("qwen4_tokens_generated_total"), pr = Metric("qwen4_prompt_tokens_total");
            if (!double.IsNaN(req))
            {
                if (baseReq < 0 || req < baseReq) { baseReq = req; baseGen = gen; basePrompt = pr; }
                else if (req > baseReq)
                {
                    Hist.AddRequest(new ReqPoint
                    {
                        T = DateTime.Now, Decode = Metric("qwen4_decode_tps_last"), Prefill = Metric("qwen4_prefill_tps_last"),
                        Acc = Metric("qwen4_mtp_acceptance_ratio"), Gen = (long)(gen - baseGen), Prompt = (long)(pr - basePrompt),
                        Count = (int)(req - baseReq)
                    });
                    baseReq = req; baseGen = gen; basePrompt = pr;
                }
            }
            if (State != ServerState.Ready) SetState(ServerState.Ready, "");
            UpdateTooltip();
        }

        // llama-server prints per request (slot print_timing / release):
        //   prompt eval time =     812.34 ms /  1543 tokens (    0.53 ms per token,  1899.47 tokens per second)
        //          eval time =    4021.77 ms /   180 tokens (   22.34 ms per token,    44.76 tokens per second)
        //   draft acceptance rate = 0.71234 (  120 accepted /   168 generated)      (only with a draft model)
        // "prompt eval" counts only the tokens actually processed (a cached prefix is not included). Older builds say "runs".
        static readonly System.Text.RegularExpressions.Regex RxPromptEval = new System.Text.RegularExpressions.Regex(
            @"prompt eval time\s*=\s*([0-9.]+)\s*ms\s*/\s*(\d+)\s*tokens");
        static readonly System.Text.RegularExpressions.Regex RxEval = new System.Text.RegularExpressions.Regex(
            @"(?<!prompt )eval time\s*=\s*([0-9.]+)\s*ms\s*/\s*(\d+)\s*(?:tokens|runs)");
        static readonly System.Text.RegularExpressions.Regex RxDraft = new System.Text.RegularExpressions.Regex(
            @"draft acceptance rate\s*=\s*([0-9.]+)");

        // Runs on the process reader threads.
        void ParseLlamaLine(string line, Process src)
        {
            if (line.IndexOf(" time", StringComparison.Ordinal) < 0 && line.IndexOf("draft acceptance", StringComparison.Ordinal) < 0) return;
            var inv = CultureInfo.InvariantCulture;
            System.Text.RegularExpressions.Match m;
            double v;
            lock (llLock)
            {
                if ((m = RxPromptEval.Match(line)).Success)
                {
                    llPromptMs = double.TryParse(m.Groups[1].Value, NumberStyles.Float, inv, out v) ? v : double.NaN;
                    llPromptTok = long.Parse(m.Groups[2].Value, inv);
                    return;
                }
                if ((m = RxDraft.Match(line)).Success)
                {
                    if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, inv, out v)) BeginInvokeUi(delegate { OnLlamaDraft(v, src); });
                    return;
                }
                if ((m = RxEval.Match(line)).Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, inv, out v))
                {
                    long n = long.Parse(m.Groups[2].Value, inv);
                    var r = new ReqPoint
                    {
                        T = DateTime.Now, Decode = v > 0 ? n * 1000.0 / v : 0, Acc = double.NaN, Gen = n, Prompt = llPromptTok, Count = 1,
                        Prefill = llPromptMs > 0 ? llPromptTok * 1000.0 / llPromptMs : 0
                    };
                    llPromptMs = double.NaN; llPromptTok = 0;
                    BeginInvokeUi(delegate { OnLlamaRequest(r, src); });
                }
            }
        }

        // Krater prints one line per finished request (serve/service.py done_line); pp = prompt tokens / of them cached:
        //   [server] s1 done  pp=25536/0c 3.6s 7160t/s  tg=400 283.9t/s acc=47% dl=2.4  ttft=0.1s  end=length
        // The prompt rate is only there from 512 new tokens on, else it follows from the time (rounded to 0.1 s, so rough).
        static readonly System.Text.RegularExpressions.Regex RxKrater = new System.Text.RegularExpressions.Regex(
            @"^\[server\] s\S* done\s+pp=(\d+)/(\d+)c(?: ([0-9.]+)s)?(?: ([0-9.]+)t/s)?\s+tg=(\d+)(?: ([0-9.]+)t/s)?(?: acc=(\d+)%)?");

        // Runs on the process reader threads.
        void ParseKraterLine(string line, Process src)
        {
            int err = line.IndexOf("[server] error: ", StringComparison.Ordinal);
            if (err >= 0)
            {
                string why = line.Substring(err + 16);
                BeginInvokeUi(delegate { if (ReferenceEquals(src, proc) && State == ServerState.Starting) kraterError = why; });
                return;
            }
            var m = RxKrater.Match(line);
            if (!m.Success) return;
            Func<int, double> num = g =>
            {
                double v;
                return m.Groups[g].Success && double.TryParse(m.Groups[g].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
            };
            double secs = num(3), rate = num(4), dec = num(6);
            long prompt = Math.Max(0, (long)(num(1) - num(2)));
            var r = new ReqPoint
            {
                T = DateTime.Now, Decode = double.IsNaN(dec) ? 0 : dec, Acc = num(7) / 100, Gen = (long)num(5), Prompt = prompt, Count = 1,
                Prefill = !double.IsNaN(rate) ? rate : secs > 0 ? prompt / secs : 0
            };
            BeginInvokeUi(delegate { OnLlamaRequest(r, src); });
        }

        void OnLlamaRequest(ReqPoint r, Process src)
        {
            if (!ReferenceEquals(src, proc)) return; // an old, already replaced process
            if (!double.IsNaN(llAccPending)) { r.Acc = llAccPending; llAccPending = double.NaN; }
            Hist.AddRequest(r);
            llReq++; llGen += r.Gen; llPrompt += r.Prompt;
            UpdateTooltip();
            if (mini != null && !mini.IsDisposed) mini.Invalidate();
        }

        // The acceptance line may come before or after the timing lines of its request.
        void OnLlamaDraft(double acc, Process src)
        {
            if (!ReferenceEquals(src, proc)) return;
            var lr = Hist.LastRequest;
            if (lr != null && double.IsNaN(lr.Acc) && (DateTime.Now - lr.T).TotalSeconds < 2) lr.Acc = acc;
            else llAccPending = acc;
        }

        // Warn once per server run when the spill persists for 3 polls (~6 s; a short blip during a big allocation is
        // ignored); the hint stays in the status window until the spill is gone.
        void CheckVramSpill(string hint)
        {
            double spill = Metric("qwen4_vram_spill_mib");
            if (double.IsNaN(spill)) return; // server without WDDM metrics (older build)
            VramSpillMiB = spill;
            if (spill < SpillWarnMiB)
            {
                if (spill < SpillWarnMiB / 2 && VramHint != null) { Log("[tray] VRAM spill gone (" + spill.ToString("0") + " MiB)"); VramHint = null; }
                if (spill < SpillWarnMiB / 2) spillHits = 0;
                return;
            }
            if (hint != null) nextHintAt = DateTime.Now.AddSeconds(30);
            if (++spillHits < 3) return;
            if (hint != null || VramHint == null) VramHint = hint ?? BuildVramHint(spill, GpuPid);
            if (spillWarned) return;
            spillWarned = true;
            Log("[tray] WARNING: " + VramHint.Replace(Environment.NewLine, " "));
            icon.ShowBalloonTip(10000, L.T("Tokenkessel: VRAM voll", "Tokenkessel: VRAM full"),
                string.Format(Ui.Cul, L.T("Windows hat ~{0:N0} MB in den Arbeitsspeicher ausgelagert, die Ausgabe ist ca. 10 % langsamer. Klicken für Abhilfe.",
                                          "Windows moved ~{0:N0} MB into system RAM, output is about 10 % slower. Click for how to fix it."), spill),
                ToolTipIcon.Warning);
        }

        // What to do about a VRAM spill, tailored to this machine: desktop on the server's GPU + another GPU present →
        // move the display; the largest other users of the GPU; per-app GPU assignment; smaller KV cache / context.
        static readonly string[] NotClosable =
        {
            "csrss", "explorer", "shellexperiencehost", "startmenuexperiencehost", "searchhost", "searchapp", "lockapp",
            "textinputhost", "shellhost", "applicationframehost", "systemsettings", "tokenkessel", "qwen4tray"
        };

        string BuildVramHint(double spill, int pid)
        {
            var cu = Ui.Cul;
            var ag = ActiveGpu;
            bool desktopOnGpu;
            List<string> otherGpus;
            DisplayInfo.Query(ag != null ? ag.Name : null, out desktopOnGpu, out otherGpus);
            var users = gpu.TopOthers(pid);
            double dwm = 0;
            var apps = new List<string>();
            foreach (var u in users)
            {
                if (string.Equals(u.Key, "dwm", StringComparison.OrdinalIgnoreCase)) { dwm = u.Value; continue; }
                if (Array.IndexOf(NotClosable, u.Key.ToLowerInvariant()) >= 0) continue; // Windows shell / this tray
                if (apps.Count < 5 && u.Value >= 32) apps.Add(string.Format(cu, "{0} {1:N0} MB", u.Key, u.Value));
            }
            string nl = Environment.NewLine;
            var sb = new StringBuilder();
            sb.Append(string.Format(cu, L.T("VRAM voll: Windows hat ~{0:N0} MB des Servers in den Arbeitsspeicher ausgelagert, die Ausgabe ist dadurch ca. 10 % langsamer. Abhilfe:",
                                            "VRAM full: Windows moved ~{0:N0} MB of the server into system RAM, so output is about 10 % slower. To fix it:"), spill));
            if (desktopOnGpu && otherGpus.Count > 0)
                sb.Append(nl).Append(string.Format(cu, L.T("• Bildschirm an die andere Grafik ({0}) anschließen bzw. den Desktop nur dort anzeigen{1}",
                                                           "• Connect the monitor to the other GPU ({0}) or show the desktop only there{1}"),
                    otherGpus[0], dwm >= 64 ? string.Format(cu, L.T(" – der Desktop belegt auf dieser GPU {0:N0} MB", " – the desktop uses {0:N0} MB on this GPU"), dwm) : ""));
            if (apps.Count > 0)
                sb.Append(nl).Append(L.T("• Programme schließen, die diese GPU nutzen: ", "• Close apps that use this GPU: ")).Append(string.Join(", ", apps.ToArray()));
            else
                sb.Append(nl).Append(L.T("• Programme schließen, die diese GPU nutzen (Task-Manager > Details > Spalte „Dedizierter GPU-Speicher“)",
                                         "• Close apps that use this GPU (Task Manager > Details > column \"Dedicated GPU memory\")"));
            if (otherGpus.Count > 0)
                sb.Append(nl).Append(L.T("• oder diese Programme einer anderen GPU zuweisen: Einstellungen > System > Anzeige > Grafik > App > Optionen > Energiesparmodus (danach App neu starten)",
                                         "• or assign them to another GPU: Settings > System > Display > Graphics > app > Options > Power saving (then restart the app)"));
            if (activeLlama && Cfg.LlamaMmproj() != null && Cfg.LlamaVisionOnGpu)
                sb.Append(nl).Append(L.T("• oder in den Einstellungen die Bildeingabe auf die CPU legen (spart ~1,8 GB VRAM)",
                                         "• or put the image input on the CPU in the settings (saves ~1.8 GB VRAM)"));
            sb.Append(nl).Append(Cfg.Kv == "q8_0"
                ? L.T("• oder in den Einstellungen KV-Cache q4_0 bzw. einen kleineren Kontext wählen", "• or choose KV cache q4_0 or a smaller context in the settings")
                : L.T("• oder in den Einstellungen einen kleineren Kontext wählen", "• or choose a smaller context in the settings"));
            return sb.ToString();
        }

        public double Metric(string key)
        {
            double v;
            var m = Metrics;
            return m != null && m.TryGetValue(key, out v) ? v : double.NaN;
        }

        static Dictionary<string, double> ParseMetrics(string text)
        {
            var d = new Dictionary<string, double>();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int sp = line.LastIndexOf(' ');
                double v;
                if (sp > 0 && double.TryParse(line.Substring(sp + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    d[line.Substring(0, sp)] = v;
            }
            return d;
        }

        static string Http(string url, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return resp.StatusCode == HttpStatusCode.OK ? sr.ReadToEnd() : null;
            }
            catch { return null; }
        }

        // ----------------------------------------------------------------------------------------------- state helpers
        // "Busy" = the server's GPU engine is working (a request is being processed right now).
        public bool Busy
        {
            get
            {
                var s = Hist.LastFresh;
                return State == ServerState.Ready && s != null && !double.IsNaN(s.GpuSrv) && s.GpuSrv >= 8;
            }
        }

        public void StateLook(out string word, out Color col)
        {
            var p = Pal.Cur;
            switch (State)
            {
                case ServerState.Ready:
                    if (Busy) { word = L.T("Rechnet", "Computing"); col = p.S1; } else { word = L.T("Bereit", "Ready"); col = p.Good; }
                    break;
                case ServerState.Starting: word = L.T("Lädt", "Loading"); col = p.Warn; break;
                case ServerState.Error: word = L.T("Fehler", "Error"); col = p.Crit; break;
                default: word = L.T("Gestoppt", "Stopped"); col = p.Idle; break;
            }
        }

        // Detail text for the current state (loading progress, error message); empty when ready/stopped.
        public string StateText
        {
            get
            {
                if (State == ServerState.Starting)
                    return L.T("Modell wird geladen… ", "Loading model… ") + (int)(DateTime.Now - StartedAt).TotalSeconds + " s";
                return StateDetail ?? "";
            }
        }

        void SetState(ServerState st, string detail)
        {
            State = st;
            StateDetail = detail;
            UpdateIcon();
            UpdateTooltip();
            if (mini != null && !mini.IsDisposed) mini.Invalidate();
        }

        void UpdateIcon()
        {
            var ic = State == ServerState.Ready && Busy ? busyIcon : icons[State];
            if (!ReferenceEquals(ic, shownIcon)) { icon.Icon = ic; shownIcon = ic; }
        }

        void Fail(string msg)
        {
            Log("[tray] ERROR: " + msg);
            SetState(ServerState.Error, msg);
            icon.ShowBalloonTip(5000, Settings.BackendTitle(BackendMode), msg, ToolTipIcon.Error);
        }

        void UpdateTooltip()
        {
            string t, n = Label + ": ";
            switch (State)
            {
                case ServerState.Ready:
                    var lr = Hist.LastRequest;
                    double tps = lr != null ? lr.Decode : Metric("qwen4_decode_tps_last");
                    var s = Hist.LastFresh;
                    if (Busy) t = n + L.T("rechnet · GPU ", "computing · GPU ") + s.GpuSrv.ToString("0") + " %";
                    else t = n + L.T("bereit · Port ", "ready · port ") + Cfg.Port + (tps > 0 ? " · " + tps.ToString("0") + " tok/s" : "");
                    break;
                case ServerState.Starting: t = n + L.T("lädt… ", "loading… ") + (int)(DateTime.Now - StartedAt).TotalSeconds + " s"; break;
                case ServerState.Error: t = n + L.T("Fehler – Status öffnen", "error – open status"); break;
                default: t = n + L.T("gestoppt", "stopped"); break;
            }
            icon.Text = t.Length > 63 ? t.Substring(0, 63) : t;
        }

        void UpdateMenu()
        {
            bool running = proc != null && !proc.HasExited;
            miStart.Enabled = !running;
            miStop.Enabled = running;
            miRestart.Enabled = running;
            for (int i = 0; i < miMtp.DropDownItems.Count; i++) ((ToolStripMenuItem)miMtp.DropDownItems[i]).Checked = i == Cfg.Mtp;
            miMtp.Enabled = Cfg.BackendIndex == 0; // MTP exists only in the Qwen4 engine
            for (int i = 0; i < miBackend.DropDownItems.Count; i++) ((ToolStripMenuItem)miBackend.DropDownItems[i]).Checked = i == Cfg.BackendIndex;
            miBackend.DropDownItems[2].Visible = Cfg.Krater || File.Exists(Cfg.KraterExe); // not in the package: only when it is set up
            miBackend.Text = L.T("Backend: ", "Backend: ") + Cfg.BackendLabel;
            foreach (ToolStripMenuItem it in miLang.DropDownItems) it.Checked = (string)it.Tag == (Cfg.Language == "de" || Cfg.Language == "en" ? Cfg.Language : "auto");
            miAutoload.Checked = Cfg.AutoStartServer;
            miAutostart.Checked = IsAutostart();
            miMini.Checked = Cfg.ShowMini;
        }

        // ----------------------------------------------------------------------------------------------- windows
        public void ShowStatusFromOtherThread() { BeginInvokeUi(delegate { ShowStatus(); }); }

        public void ShowStatus()
        {
            if (statusForm == null || statusForm.IsDisposed) statusForm = new StatusForm(this);
            statusForm.Show();
            if (statusForm.WindowState == FormWindowState.Minimized) statusForm.WindowState = FormWindowState.Normal;
            statusForm.Activate();
        }

        public void ShowSettings()
        {
            if (settingsForm == null || settingsForm.IsDisposed) settingsForm = new SettingsForm(this);
            settingsForm.Show();
            if (settingsForm.WindowState == FormWindowState.Minimized) settingsForm.WindowState = FormWindowState.Normal;
            settingsForm.Activate();
        }

        public void SetMiniVisible(bool on)
        {
            Cfg.ShowMini = on;
            Cfg.Save();
            UpdateMini();
            if (statusForm != null && !statusForm.IsDisposed) statusForm.RefreshView();
        }

        public void SetMiniOpacity(int pct)
        {
            Cfg.MiniOpacity = Math.Max(30, Math.Min(100, pct));
            Cfg.Save();
            UpdateMini();
        }

        public void SaveMiniPos(Point p)
        {
            Cfg.MiniX = p.X; Cfg.MiniY = p.Y;
            Cfg.Save();
        }

        void UpdateMini()
        {
            if (Cfg.ShowMini)
            {
                if (mini == null || mini.IsDisposed) mini = new MiniForm(this);
                mini.Opacity = Cfg.MiniOpacity / 100.0;
                if (!mini.Visible) mini.Show();
                mini.Invalidate();
            }
            else if (mini != null)
            {
                if (!mini.IsDisposed) mini.Close();
                mini = null;
            }
        }

        public void SetLanguage(string code)
        {
            if (code == Cfg.Language) return;
            Cfg.Language = code;
            Cfg.Save();
            if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.Close();
            ApplyLanguage();
        }

        void ApplyLanguage()
        {
            L.Apply(Cfg.Language);
            BuildMenu();
            RebuildWindows();
            UpdateTooltip();
        }

        // Called by the settings dialog. Restarts the server (after asking) if a server parameter changed.
        public void ApplySettings(Settings ns, bool winStart)
        {
            string oldSig = Cfg.ServerSignature(), oldTheme = Cfg.Theme, oldLang = Cfg.Language;
            ns.MiniX = Cfg.MiniX; ns.MiniY = Cfg.MiniY; // the widget may have been moved while the dialog was open
            Cfg = ns;
            Cfg.Save();
            if (winStart != IsAutostart()) SetAutostart(winStart);
            if (oldTheme != Cfg.Theme) Pal.Apply(Cfg.Theme);
            if (oldLang != Cfg.Language) ApplyLanguage();
            else if (oldTheme != Cfg.Theme) RebuildWindows();
            UpdateMini();
            if (statusForm != null && !statusForm.IsDisposed) statusForm.RefreshView();
            if (Pid > 0 && oldSig != Cfg.ServerSignature())
            {
                var r = MessageBox.Show(L.T("Die Server-Einstellungen wurden geändert.\n\nServer jetzt neu starten, um sie zu übernehmen?",
                                            "The server settings have changed.\n\nRestart the server now to apply them?"),
                                        "Tokenkessel", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r == DialogResult.Yes) RestartServer();
            }
        }

        // Recreates the status window and the mini widget (theme or language changed).
        void RebuildWindows()
        {
            bool statusVisible = statusForm != null && !statusForm.IsDisposed && statusForm.Visible;
            if (statusForm != null && !statusForm.IsDisposed) statusForm.ForceClose();
            statusForm = null;
            if (mini != null && !mini.IsDisposed) mini.Close();
            mini = null;
            if (statusVisible) ShowStatus();
            UpdateMini();
        }

        // Switches between the backends (Settings.Backends); a running server is restarted with the other backend
        // (only one server fits into VRAM).
        public void SetBackend(string backend)
        {
            if (backend == Cfg.Backend) return;
            Cfg.Backend = backend;
            Cfg.Save();
            if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.Close();
            if (statusForm != null && !statusForm.IsDisposed) statusForm.RefreshView();
            if (mini != null && !mini.IsDisposed) mini.Invalidate();
            UpdateTooltip();
            if (proc != null && !proc.HasExited) RestartServer();
        }

        public void SetMtp(int m)
        {
            if (m == Cfg.Mtp) return;
            Cfg.Mtp = m;
            Cfg.Save();
            if (proc != null && !proc.HasExited) RestartServer();
        }

        public void CopyUrl()
        {
            try { Clipboard.SetText(Cfg.ApiUrl); icon.ShowBalloonTip(2000, "Tokenkessel", Cfg.ApiUrl + L.T(" kopiert", " copied"), ToolTipIcon.Info); } catch { }
        }

        public void OpenLog() { OpenFile(LogFile); }
        public void OpenSettingsFile() { OpenFile(Cfg.File); }

        static void OpenFile(string path)
        {
            try { if (File.Exists(path)) Process.Start(new ProcessStartInfo("notepad.exe", Settings.Quote(path)) { UseShellExecute = true }); } catch { }
        }

        void ToggleAutoload() { Cfg.AutoStartServer = !Cfg.AutoStartServer; Cfg.Save(); }

        public bool IsAutostart()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(RunValue) != null;
            }
            catch { return false; }
        }

        void SetAutostart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (!on) k.DeleteValue(RunValue, false);
                    else
                    {
                        k.SetValue(RunValue, Settings.Quote(Application.ExecutablePath));
                        k.DeleteValue(OldRunValue, false); // otherwise both trays start at logon
                    }
                }
            }
            catch { }
        }

        // Update over an installation from before the rename: its autostart entry (Qwen4Tray.exe in this folder) moves to
        // this exe. An entry of another folder (e.g. the production install seen from a development build) stays as it is.
        static void MigrateAutostart()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    var old = k == null ? null : k.GetValue(OldRunValue) as string;
                    if (old == null) return;
                    string oldExe = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "Qwen4Tray.exe");
                    if (!string.Equals(old.Trim().Trim('"'), oldExe, StringComparison.OrdinalIgnoreCase)) return;
                    k.SetValue(RunValue, Settings.Quote(Application.ExecutablePath));
                    k.DeleteValue(OldRunValue, false);
                }
            }
            catch { }
        }

        void ExitApp()
        {
            StopServer(true);
            timer.Stop();
            if (mini != null && !mini.IsDisposed) mini.Close();
            if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.Close();
            if (statusForm != null && !statusForm.IsDisposed) statusForm.ForceClose();
            icon.Visible = false;
            lock (logLock) { if (logWriter != null) { logWriter.Dispose(); logWriter = null; } }
            ExitThread();
        }

        // ----------------------------------------------------------------------------------------------- log
        void OpenLogWriter()
        {
            lock (logLock)
            {
                if (logWriter != null) return;
                try
                {
                    var fi = new FileInfo(LogFile);
                    if (fi.Exists && fi.Length > 5 * 1024 * 1024) File.Delete(LogFile + ".old"); // keep one rotated copy
                    if (fi.Exists && fi.Length > 5 * 1024 * 1024) File.Move(LogFile, LogFile + ".old");
                    logWriter = new StreamWriter(LogFile, true, new UTF8Encoding(false)) { AutoFlush = true };
                }
                catch { }
            }
        }

        public void Log(string line)
        {
            lock (logLock)
            {
                logTail.AddLast(line);
                while (logTail.Count > 300) logTail.RemoveFirst();
                try { if (logWriter != null) logWriter.WriteLine(line); } catch { }
            }
        }

        public string LogTailText(int maxLines)
        {
            lock (logLock)
            {
                var sb = new StringBuilder();
                int skip = Math.Max(0, logTail.Count - maxLines), i = 0;
                foreach (var l in logTail) { if (i++ >= skip) sb.Append(l).Append("\r\n"); }
                return sb.ToString();
            }
        }

        void BeginInvokeUi(MethodInvoker a)
        {
            try { invoker.BeginInvoke(a); } catch { }
        }

        static Icon MakeIcon(Color c)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);
                    using (var b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                    // Kettle with three tokens rising from it: the shape of the app icon (make-icon.ps1).
                    using (var p = new GraphicsPath())
                    using (var rim = new Pen(Color.White, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        p.AddBezier(24f, 16f, 25f, 28f, 7f, 28f, 8f, 16f);
                        p.CloseFigure();
                        g.FillPath(Brushes.White, p);
                        g.DrawLine(rim, 7.5f, 15.5f, 24.5f, 15.5f);
                        g.FillEllipse(Brushes.White, 9f, 8.2f, 3.6f, 3.6f);
                        g.FillEllipse(Brushes.White, 14.2f, 5.2f, 3.6f, 3.6f);
                        g.FillEllipse(Brushes.White, 19.4f, 8.2f, 3.6f, 3.6f);
                    }
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Look & feel: palette (dark/light, chart colours from the data-viz reference palette), fonts, DPI helpers.
    // ---------------------------------------------------------------------------------------------------------------
    sealed class Pal
    {
        public static readonly Color GoodColor = Color.FromArgb(0x0a, 0xac, 0x23);
        public static Pal Cur = Make(true);

        public bool Dark;
        public Color Plane, Surface, Raised, Border, Ink, Ink2, Grid, Axis, S1, S2, Good, Warn, Crit, Idle;

        static Color H(int rgb) { return Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        public static Pal Make(bool dark)
        {
            var p = new Pal { Dark = dark, Good = GoodColor, Warn = H(0xfbb315), Crit = H(0xdc3c3d), Idle = H(0x8b949e) };
            if (dark)
            {
                p.Plane = H(0x0f0f0f); p.Surface = H(0x191919); p.Raised = H(0x262626); p.Border = H(0x2e2e2e);
                p.Ink = H(0xefefef); p.Ink2 = H(0x9c9c9c); p.Grid = H(0x303030); p.Axis = H(0x474747);
                p.S1 = H(0x338ced); p.S2 = H(0xe76624);
            }
            else
            {
                p.Plane = H(0xf4f4f4); p.Surface = H(0xffffff); p.Raised = H(0xf0f0f0); p.Border = H(0xdedede);
                p.Ink = H(0x191919); p.Ink2 = H(0x666666); p.Grid = H(0xe7e7e7); p.Axis = H(0xc2c2c2);
                p.S1 = H(0x257de0); p.S2 = H(0xf47230); p.Idle = H(0x6e7681);
            }
            return p;
        }

        public static void Apply(string mode)
        {
            bool dark = mode == "dark" || (mode != "light" && SystemDark());
            Cur = Make(dark);
        }

        static bool SystemDark()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    var v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }
    }

    static class Fx
    {
        public static readonly Font Base = new Font("Segoe UI", 9f);
        public static readonly Font Small = new Font("Segoe UI", 8.25f);
        public static readonly Font SmallBold = new Font("Segoe UI Semibold", 8.25f);
        public static readonly Font Title = new Font("Segoe UI Semibold", 9.75f);
        public static readonly Font Section = new Font("Segoe UI Semibold", 10.5f);
        public static readonly Font Value = new Font("Segoe UI Semibold", 19f);
        public static readonly Font Head = new Font("Segoe UI Semibold", 15f);
        public static readonly Font Mini = new Font("Segoe UI Semibold", 15f);
        public static readonly Font Mono = new Font("Consolas", 9f);
    }

    static class Ui
    {
        public static float S = 1f; // DPI scale (process is system-DPI aware)
        static readonly CultureInfo deDE = CultureInfo.GetCultureInfo("de-DE"), enUS = CultureInfo.GetCultureInfo("en-US");
        public static CultureInfo Cul { get { return L.De ? deDE : enUS; } } // number formatting of the UI language
        public const TextFormatFlags TF = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        public static void Init()
        {
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) S = g.DpiX / 96f; } catch { S = 1f; }
        }

        public static int D(float px) { return (int)Math.Round(px * S); }
        public static float Df(float px) { return px * S; }

        public static Size Measure(IDeviceContext g, string s, Font f)
        {
            return TextRenderer.MeasureText(g, string.IsNullOrEmpty(s) ? " " : s, f, Size.Empty, TF);
        }

        public static void Text(IDeviceContext g, string s, Font f, int x, int y, Color c)
        {
            TextRenderer.DrawText(g, s, f, new Point(x, y), c, TF);
        }

        public static void TextIn(IDeviceContext g, string s, Font f, Rectangle r, Color c, TextFormatFlags extra)
        {
            TextRenderer.DrawText(g, s, f, r, c, TF | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | extra);
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d < 1) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Bar with rounded data end (top) and a square baseline.
        public static GraphicsPath RoundTop(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height * 2));
            if (d < 1) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddLine(r.Right, r.Y + d / 2, r.Right, r.Bottom);
            p.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
            p.CloseFigure();
            return p;
        }

        public static Color Mix(Color a, Color b, double t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        // Dark title bar + caption colour matching the window (Windows 10 2004+/11; ignored elsewhere).
        public static void StyleWindow(Form f)
        {
            try
            {
                int dark = Pal.Cur.Dark ? 1 : 0;
                DwmSetWindowAttribute(f.Handle, 20, ref dark, 4);
                var c = Pal.Cur.Plane;
                int colorref = c.R | (c.G << 8) | (c.B << 16);
                DwmSetWindowAttribute(f.Handle, 35, ref colorref, 4);
            }
            catch { }
        }

        public static bool RoundCorners(Form f)
        {
            try { int pref = 2; return DwmSetWindowAttribute(f.Handle, 33, ref pref, 4) == 0; } catch { return false; }
        }

        public static void DarkScrollbars(Control c)
        {
            if (!Pal.Cur.Dark) return;
            try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { }
        }

        public static string Ago(DateTime t)
        {
            var d = DateTime.Now - t;
            if (d.TotalSeconds < 10) return L.T("gerade eben", "just now");
            if (d.TotalSeconds < 60) return L.T("vor " + (int)d.TotalSeconds + " s", (int)d.TotalSeconds + " s ago");
            if (d.TotalMinutes < 60) return L.T("vor " + (int)d.TotalMinutes + " min", (int)d.TotalMinutes + " min ago");
            string h = d.TotalHours.ToString("0.#", Cul);
            return L.T("vor " + h + " h", h + " h ago");
        }

        public static string Dur(TimeSpan t)
        {
            return t.TotalHours >= 1 ? string.Format("{0}:{1:00}:{2:00} h", (int)t.TotalHours, t.Minutes, t.Seconds)
                 : t.TotalMinutes >= 1 ? string.Format("{0}:{1:00} min", t.Minutes, t.Seconds) : string.Format("{0} s", t.Seconds);
        }

        public static string N(double v, string fmt) { return double.IsNaN(v) ? "–" : v.ToString(fmt, Cul); }
    }

    sealed class FlatBtn : Button
    {
        public bool Primary, Selected, Ghost;

        public FlatBtn(string text, bool primary = false, bool ghost = false)
        {
            Text = text; Primary = primary; Ghost = ghost;
            FlatStyle = FlatStyle.Flat;
            AutoSize = true;
            Font = Fx.Base;
            Padding = new Padding(Ui.D(8), 0, Ui.D(8), 0);
            MinimumSize = new Size(0, Ui.D(32));
            Margin = new Padding(Ui.D(3), 0, Ui.D(3), 0);
            Cursor = Cursors.Hand;
            UseVisualStyleBackColor = false;
            AccessibleRole = AccessibleRole.PushButton;
            Restyle();
        }

        protected override bool ShowFocusCues { get { return false; } }

        public void Restyle()
        {
            var p = Pal.Cur;
            Color bg = Primary ? p.S1 : Ghost && !Selected ? p.Plane : p.Raised;
            BackColor = bg;
            ForeColor = Primary ? Color.White : Ghost && !Selected ? p.Ink2 : p.Ink;
            FlatAppearance.BorderSize = 1;
            FlatAppearance.BorderColor = Primary ? p.S1 : Selected ? p.S1 : Ghost ? bg : p.Border;
            FlatAppearance.MouseOverBackColor = Ui.Mix(bg, p.Ink, 0.08);
            FlatAppearance.MouseDownBackColor = Ui.Mix(bg, p.Ink, 0.15);
        }
    }

    sealed class MenuColors : ProfessionalColorTable
    {
        static Pal P { get { return Pal.Cur; } }
        public override Color ToolStripDropDownBackground { get { return P.Surface; } }
        public override Color ImageMarginGradientBegin { get { return P.Surface; } }
        public override Color ImageMarginGradientMiddle { get { return P.Surface; } }
        public override Color ImageMarginGradientEnd { get { return P.Surface; } }
        public override Color MenuItemSelected { get { return P.Raised; } }
        public override Color MenuItemSelectedGradientBegin { get { return P.Raised; } }
        public override Color MenuItemSelectedGradientEnd { get { return P.Raised; } }
        public override Color MenuItemPressedGradientBegin { get { return P.Raised; } }
        public override Color MenuItemPressedGradientEnd { get { return P.Raised; } }
        public override Color MenuItemBorder { get { return P.Border; } }
        public override Color MenuBorder { get { return P.Border; } }
        public override Color SeparatorDark { get { return P.Border; } }
        public override Color SeparatorLight { get { return P.Border; } }
        public override Color CheckBackground { get { return P.Raised; } }
        public override Color CheckSelectedBackground { get { return P.Raised; } }
        public override Color CheckPressedBackground { get { return P.Raised; } }
    }

    sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (!e.Item.Enabled)
            {
                TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, Pal.Cur.Ink2, e.TextFormat);
                return;
            }
            e.TextColor = Pal.Cur.Ink;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Pal.Cur.Ink2;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            var g = e.Graphics;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Pal.Cur.Ink, Math.Max(1.5f, Ui.Df(1.6f))) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[]
                {
                    new PointF(r.X + r.Width * 0.22f, r.Y + r.Height * 0.52f),
                    new PointF(r.X + r.Width * 0.42f, r.Y + r.Height * 0.72f),
                    new PointF(r.X + r.Width * 0.80f, r.Y + r.Height * 0.30f)
                });
            g.SmoothingMode = old;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Chart: time-based line / stacked area / dot / bar chart with gridlines, legend and hover tooltip.
    // ---------------------------------------------------------------------------------------------------------------
    enum ChartKind { Lines, Stacked, Dots, Bars }

    sealed class Series
    {
        public readonly string Name;
        public readonly Color Color;
        public readonly List<double> Y = new List<double>();
        public Series(string name, Color color) { Name = name; Color = color; }
    }

    sealed class ChartData
    {
        public readonly List<DateTime> X = new List<DateTime>();
        public readonly List<Series> S = new List<Series>();
        public List<string> Tips;       // Dots/Bars: tooltip per point ('\n' separated lines)
        public double BarSec;           // Bars: bucket width
        public double RefValue = double.NaN;
        public string RefLabel;
    }

    sealed class Chart : Control
    {
        public string Title = "", Unit = "", Format = "N0", Empty = L.T("Keine Daten im gewählten Zeitraum", "No data in the selected range");
        public ChartKind Kind;
        public double FixedMax = double.NaN, MinMax = 1;
        public Func<DateTime, DateTime, ChartData> Source;
        public Func<double> RangeSec;
        Point mouse = new Point(-1, -1);
        const double GapSec = 7; // a line is broken when samples are further apart (server stopped / tray busy)

        public Chart()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseMove(MouseEventArgs e) { mouse = e.Location; Invalidate(); base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { mouse = new Point(-1, -1); Invalidate(); base.OnMouseLeave(e); }

        string Fmt(double v) { return Ui.N(v, Format) + Unit; }

        static double NiceStep(double v)
        {
            if (v <= 0 || double.IsNaN(v)) return 1;
            double e = Math.Pow(10, Math.Floor(Math.Log10(v)));
            foreach (double m in new[] { 1, 2, 2.5, 5, 10 }) if (m * e >= v - 1e-9) return m * e;
            return 10 * e;
        }

        double DataMax(ChartData d)
        {
            double max = 0;
            if (d == null) return max;
            for (int i = 0; i < d.X.Count; i++)
            {
                double sum = 0;
                foreach (var s in d.S)
                {
                    double v = s.Y[i];
                    if (double.IsNaN(v)) continue;
                    if (Kind == ChartKind.Stacked) sum += v; else max = Math.Max(max, v);
                }
                max = Math.Max(max, sum);
            }
            if (!double.IsNaN(d.RefValue)) max = Math.Max(max, d.RefValue);
            return max;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = Pal.Cur;
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : p.Plane);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Ui.Df(8)))
            using (var b = new SolidBrush(p.Surface))
            using (var pen = new Pen(p.Border))
            {
                g.FillPath(b, path);
                g.DrawPath(pen, path);
            }
            int pad = Ui.D(14);
            Ui.Text(g, Title, Fx.Title, pad, pad - Ui.D(2), p.Ink);
            int titleH = Ui.Measure(g, "Ag", Fx.Title).Height;

            DateTime to = DateTime.Now;
            double range = RangeSec != null ? RangeSec() : 1800;
            DateTime from = to.AddSeconds(-range);
            ChartData d = Source != null ? Source(from, to) : null;

            // Legend (only for >= 2 series; a single series is named by the title).
            if (d != null && d.S.Count >= 2)
            {
                int x = Width - pad;
                for (int i = d.S.Count - 1; i >= 0; i--)
                {
                    var s = d.S[i];
                    var sz = Ui.Measure(g, s.Name, Fx.Small);
                    x -= sz.Width;
                    Ui.Text(g, s.Name, Fx.Small, x, pad, p.Ink2);
                    x -= Ui.D(6) + Ui.D(12);
                    using (var b = new SolidBrush(s.Color))
                    using (var pth = Ui.Round(new RectangleF(x, pad + sz.Height / 2f - Ui.Df(2), Ui.Df(12), Ui.Df(4)), Ui.Df(2)))
                        g.FillPath(b, pth);
                    x -= Ui.D(14);
                }
            }

            // Y scale: 4 divisions with a "nice" step.
            double max, step;
            if (!double.IsNaN(FixedMax)) { max = FixedMax; step = max / 4; }
            else { step = NiceStep(Math.Max(DataMax(d), MinMax) / 4); max = step * 4; }
            string tickFmt = step < 1 ? "N1" : "N0";
            int yLabelW = Ui.Measure(g, max.ToString(tickFmt, Ui.Cul), Fx.Small).Width;
            var plot = Rectangle.FromLTRB(pad + yLabelW + Ui.D(8), pad + titleH + Ui.D(16), Width - pad, Height - pad - Ui.D(16));
            if (plot.Width < 30 || plot.Height < 30) return;

            Func<DateTime, float> X = t => plot.Left + (float)((t - from).TotalSeconds / range) * plot.Width;
            Func<double, float> Y = v => plot.Bottom - (float)(Math.Max(0, Math.Min(v, max)) / max) * plot.Height;

            using (var gp = new Pen(p.Grid))
            using (var ap = new Pen(p.Axis))
            {
                for (int i = 0; i <= 4; i++)
                {
                    float y = (float)Math.Round(Y(i * step)) + 0.5f;
                    g.SmoothingMode = SmoothingMode.None;
                    g.DrawLine(i == 0 ? ap : gp, plot.Left, y, plot.Right, y);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    string lbl = (i * step).ToString(tickFmt, Ui.Cul);
                    var sz = Ui.Measure(g, lbl, Fx.Small);
                    Ui.Text(g, lbl, Fx.Small, plot.Left - Ui.D(8) - sz.Width, (int)(y - sz.Height / 2f), p.Ink2);
                }
                // X ticks at round local times.
                double[] cands = { 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 };
                double iv = 3600;
                int maxTicks = Math.Max(2, Width / Ui.D(110)); // by control width -> same spacing in all charts of a row
                foreach (var c in cands) if (range / c <= maxTicks) { iv = c; break; }
                long ivT = (long)(iv * TimeSpan.TicksPerSecond);
                string xf = iv < 60 ? "HH:mm:ss" : "HH:mm";
                for (long t = (from.Ticks / ivT + 1) * ivT; t <= to.Ticks; t += ivT)
                {
                    float x = X(new DateTime(t));
                    string lbl = new DateTime(t).ToString(xf);
                    var sz = Ui.Measure(g, lbl, Fx.Small);
                    int lx = (int)(x - sz.Width / 2f);
                    if (lx < plot.Left - Ui.D(10) || lx + sz.Width > Width - Ui.D(4)) continue;
                    g.DrawLine(ap, x, plot.Bottom, x, plot.Bottom + Ui.D(3));
                    Ui.Text(g, lbl, Fx.Small, lx, plot.Bottom + Ui.D(4), p.Ink2);
                }
            }

            if (d == null || d.X.Count == 0)
            {
                var sz = Ui.Measure(g, Empty, Fx.Base);
                Ui.Text(g, Empty, Fx.Base, plot.Left + (plot.Width - sz.Width) / 2, plot.Top + (plot.Height - sz.Height) / 2, p.Ink2);
                return;
            }

            if (!double.IsNaN(d.RefValue))
            {
                float y = Y(d.RefValue);
                using (var pen = new Pen(p.Ink2, 1f) { DashStyle = DashStyle.Dash })
                    g.DrawLine(pen, plot.Left, y, plot.Right, y);
                if (!string.IsNullOrEmpty(d.RefLabel))
                {
                    var sz = Ui.Measure(g, d.RefLabel, Fx.Small);
                    Ui.Text(g, d.RefLabel, Fx.Small, plot.Right - sz.Width, (int)y - sz.Height - Ui.D(2), p.Ink2);
                }
            }

            var clip = new Rectangle(plot.Left, plot.Top - Ui.D(6), plot.Width + Ui.D(6), plot.Height + Ui.D(7));
            g.SetClip(clip);
            int n = d.X.Count;
            float lineW = Math.Max(2f, Ui.Df(2f));
            switch (Kind)
            {
                case ChartKind.Lines:
                    for (int si = d.S.Count - 1; si >= 0; si--)
                    {
                        var s = d.S[si];
                        foreach (var run in Runs(d, i => s.Y[i], X, Y))
                        {
                            if (run.Count == 1) { using (var b = new SolidBrush(s.Color)) g.FillEllipse(b, run[0].X - lineW, run[0].Y - lineW, 2 * lineW, 2 * lineW); continue; }
                            if (si == 0)
                            {
                                var poly = new List<PointF>(run) { new PointF(run[run.Count - 1].X, plot.Bottom), new PointF(run[0].X, plot.Bottom) };
                                using (var b = new SolidBrush(Color.FromArgb(p.Dark ? 46 : 36, s.Color))) g.FillPolygon(b, poly.ToArray());
                            }
                            using (var pen = new Pen(s.Color, lineW) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                                g.DrawLines(pen, run.ToArray());
                        }
                    }
                    break;

                case ChartKind.Stacked:
                {
                    var lower = new double[n];
                    var ok = new bool[n];
                    for (int i = 0; i < n; i++) foreach (var s in d.S) if (!double.IsNaN(s.Y[i])) ok[i] = true;
                    var boundaries = new List<List<PointF>>();
                    foreach (var s in d.S)
                    {
                        var upper = new double[n];
                        for (int i = 0; i < n; i++) upper[i] = lower[i] + (double.IsNaN(s.Y[i]) ? 0 : s.Y[i]);
                        var run = new List<int>();
                        Action flush = () =>
                        {
                            if (run.Count >= 2)
                            {
                                var poly = new List<PointF>();
                                foreach (int i in run) poly.Add(new PointF(X(d.X[i]), Y(upper[i])));
                                var top = new List<PointF>(poly);
                                for (int k = run.Count - 1; k >= 0; k--) poly.Add(new PointF(X(d.X[run[k]]), Y(lower[run[k]])));
                                using (var b = new SolidBrush(Color.FromArgb(215, s.Color))) g.FillPolygon(b, poly.ToArray());
                                boundaries.Add(top);
                            }
                            run.Clear();
                        };
                        for (int i = 0; i < n; i++)
                        {
                            if (!ok[i] || (run.Count > 0 && (d.X[i] - d.X[run[run.Count - 1]]).TotalSeconds > GapSec)) flush();
                            if (ok[i]) run.Add(i);
                        }
                        flush();
                        lower = upper;
                    }
                    // 2 px surface gap between the stacked fills.
                    using (var pen = new Pen(p.Surface, Math.Max(1.5f, Ui.Df(1.5f))) { LineJoin = LineJoin.Round })
                        for (int k = 0; k < boundaries.Count; k++) g.DrawLines(pen, boundaries[k].ToArray());
                    break;
                }

                case ChartKind.Dots:
                {
                    var s = d.S[0];
                    var pts = new List<PointF>();
                    for (int i = 0; i < n; i++) if (!double.IsNaN(s.Y[i])) pts.Add(new PointF(X(d.X[i]), Y(s.Y[i])));
                    if (pts.Count >= 2)
                        using (var pen = new Pen(Color.FromArgb(110, s.Color), Math.Max(1.5f, Ui.Df(1.5f))) { LineJoin = LineJoin.Round })
                            g.DrawLines(pen, pts.ToArray());
                    float r = Ui.Df(4), ring = Ui.Df(2);
                    using (var sb = new SolidBrush(p.Surface))
                    using (var cb = new SolidBrush(s.Color))
                        foreach (var pt in pts)
                        {
                            g.FillEllipse(sb, pt.X - r - ring, pt.Y - r - ring, 2 * (r + ring), 2 * (r + ring));
                            g.FillEllipse(cb, pt.X - r, pt.Y - r, 2 * r, 2 * r);
                        }
                    break;
                }

                case ChartKind.Bars:
                {
                    var s = d.S[0];
                    float bw = (float)(d.BarSec / range * plot.Width), gap = Ui.Df(1);
                    using (var b = new SolidBrush(s.Color))
                        for (int i = 0; i < n; i++)
                        {
                            double v = s.Y[i];
                            if (double.IsNaN(v) || v <= 0) continue;
                            float x0 = Math.Max(plot.Left, X(d.X[i]) + gap), x1 = X(d.X[i]) + bw - gap;
                            if (x1 - x0 < 1) x1 = x0 + 1;
                            float y = Math.Min(Y(v), plot.Bottom - 1);
                            using (var pth = Ui.RoundTop(new RectangleF(x0, y, x1 - x0, plot.Bottom - y), Ui.Df(4))) g.FillPath(b, pth);
                        }
                    break;
                }
            }
            g.ResetClip();

            if (plot.Contains(mouse)) DrawHover(g, d, plot, from, range, X, Y);
        }

        // Splits a series into polylines: breaks at NaN and time gaps; merges points on the same pixel column (max).
        static List<List<PointF>> Runs(ChartData d, Func<int, double> val, Func<DateTime, float> X, Func<double, float> Y)
        {
            var runs = new List<List<PointF>>();
            List<PointF> cur = null;
            DateTime prevT = DateTime.MinValue;
            int lastPx = int.MinValue;
            for (int i = 0; i < d.X.Count; i++)
            {
                double v = val(i);
                if (double.IsNaN(v)) { cur = null; continue; }
                var t = d.X[i];
                if (cur != null && (t - prevT).TotalSeconds > GapSec) cur = null;
                prevT = t;
                float x = X(t), y = Y(v);
                if (cur == null) { cur = new List<PointF>(); runs.Add(cur); lastPx = int.MinValue; }
                int px = (int)x;
                if (px == lastPx && cur.Count > 0)
                {
                    var q = cur[cur.Count - 1];
                    if (y < q.Y) cur[cur.Count - 1] = new PointF(q.X, y);
                }
                else { cur.Add(new PointF(x, y)); lastPx = px; }
            }
            return runs;
        }

        void DrawHover(Graphics g, ChartData d, Rectangle plot, DateTime from, double range, Func<DateTime, float> X, Func<double, float> Y)
        {
            var p = Pal.Cur;
            var lines = new List<KeyValuePair<string, Color>>();
            int n = d.X.Count;
            if (Kind == ChartKind.Lines || Kind == ChartKind.Stacked)
            {
                DateTime mt = from.AddSeconds((mouse.X - plot.Left) / (double)plot.Width * range);
                int lo = 0, hi = n;
                while (lo < hi) { int mid = (lo + hi) / 2; if (d.X[mid] < mt) lo = mid + 1; else hi = mid; }
                int best = -1;
                foreach (int c in new[] { lo - 1, lo })
                    if (c >= 0 && c < n && (best < 0 || Math.Abs((d.X[c] - mt).Ticks) < Math.Abs((d.X[best] - mt).Ticks))) best = c;
                if (best < 0 || Math.Abs(X(d.X[best]) - mouse.X) > Ui.D(30)) return;
                float x = X(d.X[best]);
                using (var pen = new Pen(p.Axis)) g.DrawLine(pen, x, plot.Top, x, plot.Bottom);
                lines.Add(new KeyValuePair<string, Color>(d.X[best].ToString("HH:mm:ss"), Color.Empty));
                double cum = 0, total = 0;
                bool any = false;
                for (int si = 0; si < d.S.Count; si++)
                {
                    var s = d.S[si];
                    double v = s.Y[best];
                    lines.Add(new KeyValuePair<string, Color>(s.Name + ":  " + Fmt(v), s.Color));
                    if (double.IsNaN(v)) continue;
                    any = true;
                    total += v;
                    float y = Kind == ChartKind.Stacked ? Y(cum += v) : Y(v);
                    DrawMarker(g, x, y, s.Color);
                }
                if (Kind == ChartKind.Stacked && any) lines.Add(new KeyValuePair<string, Color>(L.T("Gesamt:  ", "Total:  ") + Fmt(total), Color.Empty));
            }
            else if (Kind == ChartKind.Dots)
            {
                int best = -1;
                double bd = Ui.D(16);
                for (int i = 0; i < n; i++)
                {
                    double v = d.S[0].Y[i];
                    if (double.IsNaN(v)) continue;
                    double dx = X(d.X[i]) - mouse.X, dy = Y(v) - mouse.Y, dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist <= bd) { bd = dist; best = i; }
                }
                if (best < 0 || d.Tips == null) return;
                DrawMarker(g, X(d.X[best]), Y(d.S[0].Y[best]), d.S[0].Color, 1.5f);
                foreach (var l in d.Tips[best].Split('\n')) lines.Add(new KeyValuePair<string, Color>(l, Color.Empty));
            }
            else
            {
                float bw = (float)(d.BarSec / range * plot.Width);
                int hit = -1;
                for (int i = 0; i < n; i++) { float x0 = X(d.X[i]); if (mouse.X >= x0 && mouse.X < x0 + bw) { hit = i; break; } }
                if (hit < 0 || d.Tips == null) return;
                foreach (var l in d.Tips[hit].Split('\n')) lines.Add(new KeyValuePair<string, Color>(l, Color.Empty));
            }
            DrawTip(g, lines);
        }

        void DrawMarker(Graphics g, float x, float y, Color c, float scale = 1f)
        {
            float r = Ui.Df(4) * scale, ring = Ui.Df(2);
            using (var sb = new SolidBrush(Pal.Cur.Surface)) g.FillEllipse(sb, x - r - ring, y - r - ring, 2 * (r + ring), 2 * (r + ring));
            using (var cb = new SolidBrush(c)) g.FillEllipse(cb, x - r, y - r, 2 * r, 2 * r);
        }

        void DrawTip(Graphics g, List<KeyValuePair<string, Color>> lines)
        {
            if (lines.Count == 0) return;
            var p = Pal.Cur;
            int pad = Ui.D(8), sw = Ui.D(14), gapY = Ui.D(2);
            int w = 0, h = 0, lh = Ui.Measure(g, "Ag", Fx.Small).Height;
            for (int i = 0; i < lines.Count; i++)
            {
                var f = i == 0 ? Fx.SmallBold : Fx.Small;
                int lw = Ui.Measure(g, lines[i].Key, f).Width + (lines[i].Value.IsEmpty ? 0 : sw);
                w = Math.Max(w, lw);
            }
            h = lines.Count * lh + (lines.Count - 1) * gapY + 2 * pad;
            w += 2 * pad;
            int x = mouse.X + Ui.D(14);
            if (x + w > Width - Ui.D(4)) x = mouse.X - Ui.D(14) - w;
            int y = Math.Max(Ui.D(4), Math.Min(Height - h - Ui.D(4), mouse.Y - h / 2));
            using (var path = Ui.Round(new RectangleF(x, y, w, h), Ui.Df(6)))
            using (var b = new SolidBrush(p.Raised))
            using (var pen = new Pen(p.Axis))
            {
                g.FillPath(b, path);
                g.DrawPath(pen, path);
            }
            int ty = y + pad;
            for (int i = 0; i < lines.Count; i++)
            {
                int tx = x + pad;
                if (!lines[i].Value.IsEmpty)
                {
                    using (var cb = new SolidBrush(lines[i].Value))
                    using (var pth = Ui.Round(new RectangleF(tx, ty + lh / 2f - Ui.Df(2), Ui.Df(9), Ui.Df(4)), Ui.Df(2)))
                        g.FillPath(cb, pth);
                    tx += sw;
                }
                Ui.Text(g, lines[i].Key, i == 0 ? Fx.SmallBold : Fx.Small, tx, ty, p.Ink);
                ty += lh + gapY;
            }
        }
    }

    // KPI tile: caption, big value + unit, sub line, optional meter.
    sealed class Tile : Control
    {
        public string Caption = "", Value = "–", Unit = "", Sub = "";
        public double Meter = double.NaN;
        public Color MeterColor;

        public Tile()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = Pal.Cur;
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : p.Plane);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Ui.Df(8)))
            using (var b = new SolidBrush(p.Surface))
            using (var pen = new Pen(p.Border))
            {
                g.FillPath(b, path);
                g.DrawPath(pen, path);
            }
            int pad = Ui.D(14);
            Ui.TextIn(g, Caption, Fx.Small, new Rectangle(pad, pad - Ui.D(2), Width - 2 * pad, Ui.D(20)), p.Ink2, 0);
            var vs = Ui.Measure(g, Value, Fx.Value);
            int vy = pad + Ui.D(14);
            Ui.Text(g, Value, Fx.Value, pad - Ui.D(2), vy, p.Ink);
            if (!string.IsNullOrEmpty(Unit))
            {
                var us = Ui.Measure(g, Unit, Fx.Base);
                Ui.TextIn(g, Unit, Fx.Base, new Rectangle(pad + vs.Width + Ui.D(4), vy + vs.Height - us.Height - Ui.D(4),
                          Math.Max(10, Width - pad - vs.Width - 2 * pad), us.Height + Ui.D(2)), p.Ink2, 0);
            }
            bool meter = !double.IsNaN(Meter);
            int subY = Height - pad - Ui.D(15) - (meter ? Ui.D(10) : 0);
            Ui.TextIn(g, Sub, Fx.Small, new Rectangle(pad, subY, Width - 2 * pad, Ui.D(18)), p.Ink2, 0);
            if (meter)
            {
                var track = new RectangleF(pad, Height - pad - Ui.Df(4), Width - 2 * pad, Ui.Df(4));
                using (var b = new SolidBrush(p.Grid)) using (var pth = Ui.Round(track, Ui.Df(2))) g.FillPath(b, pth);
                float fw = (float)(Math.Max(0, Math.Min(1, Meter)) * track.Width);
                if (fw >= 1)
                    using (var b = new SolidBrush(MeterColor))
                    using (var pth = Ui.Round(new RectangleF(track.X, track.Y, fw, track.Height), Ui.Df(2))) g.FillPath(b, pth);
            }
        }
    }

    // Header: state dot + state word + detail line (buttons are child controls on the right).
    sealed class HeaderBar : Panel
    {
        readonly TrayContext ctx;
        public Control Buttons;

        public HeaderBar(TrayContext ctx)
        {
            this.ctx = ctx;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Pal.Cur.Plane;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = Pal.Cur;
            var g = e.Graphics;
            g.Clear(p.Plane);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            string word;
            Color col;
            ctx.StateLook(out word, out col);
            var c = ctx.Cfg;
            int x = Ui.D(22);
            var hs = Ui.Measure(g, word, Fx.Head);
            int ty = Ui.D(10);
            float dot = Ui.Df(12), cy = ty + hs.Height / 2f;
            if (ctx.Busy)
                using (var halo = new SolidBrush(Color.FromArgb(70, col))) g.FillEllipse(halo, x - Ui.Df(4), cy - dot / 2 - Ui.Df(4), dot + Ui.Df(8), dot + Ui.Df(8));
            using (var b = new SolidBrush(col)) g.FillEllipse(b, x, cy - dot / 2, dot, dot);
            Ui.Text(g, word, Fx.Head, x + Ui.D(22), ty, p.Ink);

            string detail;
            switch (ctx.State)
            {
                case ServerState.Ready:
                    detail = c.ApiUrl + "  ·  " + c.RunAlias +
                             (ctx.BackendMode != 0 ? "  ·  " + ctx.Label : "  ·  MTP " + (c.Mtp == 0 ? L.T("aus", "off") : c.Mtp.ToString())) +
                             "  ·  " + (c.Ctx % 1024 == 0 ? (c.Ctx / 1024) + "K" : c.Ctx.ToString("N0", Ui.Cul)) + L.T(" Kontext", " context");
                    break;
                case ServerState.Starting: detail = ctx.StateText + "   ·   " + c.ApiUrl; break;
                case ServerState.Error: detail = ctx.StateText; break;
                default: detail = L.T("Server läuft nicht", "Server not running") + "   ·   " + c.ApiUrl; break;
            }
            bool spill = ctx.State == ServerState.Ready && ctx.VramHint != null;
            if (spill)
                detail = string.Format(Ui.Cul, L.T("VRAM voll – ~{0:N0} MB in den RAM ausgelagert, ca. 10 % langsamer (Abhilfe: Details > VRAM)",
                                                   "VRAM full – ~{0:N0} MB moved to system RAM, about 10 % slower (fix: Details > VRAM)"), ctx.VramSpillMiB);
            int right = Buttons != null ? Buttons.Left - Ui.D(12) : Width - Ui.D(12);
            Ui.TextIn(g, detail, Fx.Small, new Rectangle(x + Ui.D(22), ty + hs.Height + Ui.D(2), Math.Max(10, right - x - Ui.D(22)), Ui.D(18)),
                      ctx.State == ServerState.Error ? p.Crit : spill ? p.Warn : p.Ink2, 0);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Status window (dashboard)
    // ---------------------------------------------------------------------------------------------------------------
    sealed class StatusForm : Form
    {
        readonly TrayContext ctx;
        readonly HeaderBar header;
        readonly FlatBtn btnStartStop, btnRestart, btnCopy, btnMini, btnSettings, btnLogFile, tabCharts, tabDetails, tabLog;
        readonly List<KeyValuePair<FlatBtn, double>> rangeBtns = new List<KeyValuePair<FlatBtn, double>>();
        readonly Tile tOut, tPrompt, tMtp, tGpu, tVram;
        readonly Control pageCharts, pageDetails, pageLog;
        readonly Chart cGpu, cSpeed, cVram, cTok;
        readonly TextBox logBox;
        readonly Dictionary<string, Label> values = new Dictionary<string, Label>();
        readonly System.Windows.Forms.Timer refresh;
        double rangeSec = 1800;
        int page;
        bool allowClose;

        // Detail rows: internal key, German label, English label.
        static readonly string[][] Rows =
        {
            new[] { "state", "Zustand", "State" }, new[] { "backend", "Backend", "Backend" }, new[] { "api", "API", "API" },
            new[] { "model", "Modell", "Model" },
            new[] { "exe", "Server-Programm", "Server program" }, new[] { "ctx", "Kontext / KV-Cache", "Context / KV cache" },
            new[] { "mtp", "MTP", "MTP" }, new[] { "reasoning", "Reasoning", "Reasoning" }, new[] { "vision", "Bildeingabe", "Image input" },
            new[] { "pid", "PID / Laufzeit", "PID / uptime" },
            new[] { "load", "Ladezeit", "Load time" }, new[] { "vram", "VRAM", "VRAM" }, new[] { "ram", "RAM (Server)", "RAM (server)" },
            new[] { "cpu", "CPU (Server)", "CPU (server)" }, new[] { "gpu", "GPU", "GPU" }, new[] { "req", "Anfragen", "Requests" },
            new[] { "gen", "Generierte Tokens", "Generated tokens" }, new[] { "prompt", "Prompt-Tokens", "Prompt tokens" },
            new[] { "kvreuse", "KV-Cache (seit Serverstart)", "KV cache (since server start)" },
            new[] { "draftx", "Draft-Vokabular aus dem Prompt", "Draft vocabulary from the prompt" },
            new[] { "last", "Letzte Anfrage", "Last request" }, new[] { "avg", "Ø letzte 20 Anfragen", "Ø last 20 requests" },
            new[] { "cmd", "Kommandozeile", "Command line" }
        };

        public StatusForm(TrayContext ctx)
        {
            this.ctx = ctx;
            var p = Pal.Cur;
            Text = "Tokenkessel – Status";
            AutoScaleMode = AutoScaleMode.None;
            Font = Fx.Base;
            BackColor = p.Plane;
            ForeColor = p.Ink;
            Icon = ctx.WindowIcon;
            StartPosition = FormStartPosition.CenterScreen;
            var wa = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(Ui.D(1040), wa.Width - Ui.D(40)), Math.Min(Ui.D(740), wa.Height - Ui.D(60)));
            MinimumSize = new Size(Math.Min(Ui.D(820), wa.Width), Math.Min(Ui.D(560), wa.Height));
            ShowInTaskbar = true;

            // Header with actions
            header = new HeaderBar(ctx) { Dock = DockStyle.Top, Height = Ui.D(66) };
            var hb = new FlowLayoutPanel
            {
                Dock = DockStyle.Right, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false,
                Padding = new Padding(0, Ui.D(16), Ui.D(14), 0), BackColor = p.Plane
            };
            btnSettings = new FlatBtn(L.T("Einstellungen…", "Settings…"));
            btnMini = new FlatBtn(L.T("Mini-Anzeige", "Mini widget"));
            btnCopy = new FlatBtn(L.T("API-URL kopieren", "Copy API URL"));
            btnRestart = new FlatBtn(L.T("Neu starten", "Restart"));
            btnStartStop = new FlatBtn(L.T("Starten", "Start"), true);
            btnSettings.Click += delegate { ctx.ShowSettings(); };
            btnMini.Click += delegate { ctx.SetMiniVisible(!ctx.Cfg.ShowMini); };
            btnCopy.Click += delegate { ctx.CopyUrl(); };
            btnRestart.Click += delegate { ctx.RestartServer(); RefreshView(); };
            btnStartStop.Click += delegate { if (ctx.Pid > 0) ctx.StopServer(true); else ctx.StartServer(); RefreshView(); };
            hb.Controls.AddRange(new Control[] { btnSettings, btnMini, btnCopy, btnRestart, btnStartStop });
            header.Controls.Add(hb);
            header.Buttons = hb;
            hb.Resize += delegate { header.Invalidate(); };

            // KPI tiles
            var tiles = new TableLayoutPanel
            {
                Dock = DockStyle.Top, Height = Ui.D(124), ColumnCount = 5, RowCount = 1,
                Padding = new Padding(Ui.D(14), Ui.D(2), Ui.D(14), Ui.D(4)), BackColor = p.Plane
            };
            tiles.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            tOut = new Tile { Caption = L.T("Ausgabe", "Output") };
            tPrompt = new Tile { Caption = L.T("Prompt-Verarbeitung", "Prompt processing") };
            tMtp = new Tile { Caption = L.T("MTP-Trefferquote", "MTP acceptance") };
            tGpu = new Tile { Caption = "GPU (Server)", MeterColor = p.S1 };
            tVram = new Tile { Caption = L.T("VRAM belegt", "VRAM used"), MeterColor = p.S1 };
            var all = new[] { tOut, tPrompt, tMtp, tGpu, tVram };
            for (int i = 0; i < all.Length; i++)
            {
                tiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
                all[i].Dock = DockStyle.Fill;
                all[i].Margin = new Padding(Ui.D(4));
                tiles.Controls.Add(all[i], i, 0);
            }

            // Tab bar + time range
            var tabbar = new Panel { Dock = DockStyle.Top, Height = Ui.D(46), Padding = new Padding(Ui.D(16), Ui.D(8), Ui.D(16), Ui.D(4)), BackColor = p.Plane };
            var left = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false, BackColor = p.Plane };
            var right = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.RightToLeft, BackColor = p.Plane };
            tabCharts = new FlatBtn(L.T("Verlauf", "History"), false, true);
            tabDetails = new FlatBtn("Details", false, true);
            tabLog = new FlatBtn(L.T("Server-Ausgabe", "Server output"), false, true);
            tabCharts.Click += delegate { SetPage(0); };
            tabDetails.Click += delegate { SetPage(1); };
            tabLog.Click += delegate { SetPage(2); };
            left.Controls.AddRange(new Control[] { tabCharts, tabDetails, tabLog });
            foreach (var r in new[] { new KeyValuePair<string, double>(L.T("2 Std", "2 h"), 7200),
                                      new KeyValuePair<string, double>(L.T("30 Min", "30 min"), 1800),
                                      new KeyValuePair<string, double>(L.T("5 Min", "5 min"), 300) })
            {
                var b = new FlatBtn(r.Key, false, true);
                double sec = r.Value;
                b.Click += delegate { rangeSec = sec; UpdateTabs(); RefreshView(); };
                right.Controls.Add(b);
                rangeBtns.Add(new KeyValuePair<FlatBtn, double>(b, sec));
            }
            btnLogFile = new FlatBtn(L.T("Log-Datei öffnen", "Open log file"));
            btnLogFile.Click += delegate { ctx.OpenLog(); };
            right.Controls.Add(btnLogFile);
            tabbar.Controls.Add(right);
            tabbar.Controls.Add(left);

            // Pages
            var content = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Ui.D(14), Ui.D(2), Ui.D(14), Ui.D(14)), BackColor = p.Plane };
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = p.Plane };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            string noReq = L.T("Noch keine Anfrage im gewählten Zeitraum", "No requests in the selected range");
            cGpu = new Chart { Title = L.T("GPU-Auslastung (%)", "GPU utilization (%)"), Unit = " %", Kind = ChartKind.Lines, FixedMax = 100, Source = GpuData };
            cSpeed = new Chart { Title = L.T("Ausgabe-Geschwindigkeit je Anfrage (tok/s)", "Output speed per request (tok/s)"), Unit = " tok/s",
                                 Kind = ChartKind.Dots, MinMax = 50, Source = SpeedData, Empty = noReq };
            cVram = new Chart { Title = L.T("VRAM belegt (GB)", "VRAM used (GB)"), Unit = " GB", Format = "N1", Kind = ChartKind.Stacked, Source = VramData };
            cTok = new Chart { Title = L.T("Generierte Tokens pro Minute", "Generated tokens per minute"), Unit = " /min", Kind = ChartKind.Bars,
                               MinMax = 10, Source = TokData, Empty = noReq };
            var charts = new[] { cGpu, cSpeed, cVram, cTok };
            for (int i = 0; i < charts.Length; i++)
            {
                charts[i].Dock = DockStyle.Fill;
                charts[i].Margin = new Padding(Ui.D(4));
                charts[i].RangeSec = () => rangeSec;
                grid.Controls.Add(charts[i], i % 2, i / 2);
            }
            pageCharts = grid;

            var details = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = p.Surface, Padding = new Padding(Ui.D(18), Ui.D(12), Ui.D(18), Ui.D(12)) };
            var dgrid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = p.Surface };
            dgrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.D(190)));
            dgrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var r in Rows)
            {
                var k = new Label { Text = L.T(r[1], r[2]), UseMnemonic = false, AutoSize = true, ForeColor = p.Ink2, Margin = new Padding(0, Ui.D(4), 0, Ui.D(4)) };
                var v = new Label { Text = "–", UseMnemonic = false, AutoSize = true, ForeColor = p.Ink, Margin = new Padding(0, Ui.D(4), 0, Ui.D(4)) };
                dgrid.Controls.Add(k); dgrid.Controls.Add(v);
                values[r[0]] = v;
            }
            values["state"].Font = Fx.Title;
            values["cmd"].Font = Fx.Small;
            details.Controls.Add(dgrid);
            details.Resize += delegate
            {
                int w = Math.Max(Ui.D(200), details.ClientSize.Width - Ui.D(250));
                foreach (var v in values.Values) v.MaximumSize = new Size(w, 0);
            };
            pageDetails = details;

            var logPanel = new Panel { Dock = DockStyle.Fill, BackColor = p.Surface, Padding = new Padding(Ui.D(10)) };
            logBox = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = false,
                Font = Fx.Mono, BackColor = p.Surface, ForeColor = p.Ink, BorderStyle = BorderStyle.None
            };
            logPanel.Controls.Add(logBox);
            pageLog = logPanel;

            content.Controls.Add(pageLog);
            content.Controls.Add(pageDetails);
            content.Controls.Add(pageCharts);

            Controls.Add(content);
            Controls.Add(tabbar);
            Controls.Add(tiles);
            Controls.Add(header);

            refresh = new System.Windows.Forms.Timer { Interval = 1000 };
            refresh.Tick += delegate { RefreshView(); };
            Shown += delegate
            {
                Ui.DarkScrollbars(logBox);
                Ui.DarkScrollbars(details);
                RefreshView();
                refresh.Start();
            };
            FormClosing += (s, e) =>
            {
                if (!allowClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
                refresh.Stop();
            };
            VisibleChanged += delegate { if (Visible) { RefreshView(); refresh.Start(); } else refresh.Stop(); };
            SetPage(0);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Ui.StyleWindow(this);
        }

        public void ForceClose()
        {
            allowClose = true;
            Close();
            Dispose();
        }

        void SetPage(int i)
        {
            page = i;
            pageCharts.Visible = i == 0;
            pageDetails.Visible = i == 1;
            pageLog.Visible = i == 2;
            UpdateTabs();
            RefreshView();
        }

        void UpdateTabs()
        {
            tabCharts.Selected = page == 0; tabDetails.Selected = page == 1; tabLog.Selected = page == 2;
            tabCharts.Restyle(); tabDetails.Restyle(); tabLog.Restyle();
            foreach (var r in rangeBtns)
            {
                r.Key.Visible = page == 0;
                r.Key.Selected = Math.Abs(r.Value - rangeSec) < 1;
                r.Key.Restyle();
            }
            btnLogFile.Visible = page == 2;
        }

        // ---------------------------------------------------------------- chart data
        string ServerName { get { return ctx.Label + L.T("-Server", " server"); } }
        static string OtherName { get { return L.T("Andere Prozesse", "Other processes"); } }

        ChartData GpuData(DateTime from, DateTime to)
        {
            var p = Pal.Cur;
            var d = new ChartData();
            var a = new Series(ServerName, p.S1);
            var b = new Series(OtherName, p.S2);
            var h = ctx.Hist.Samples;
            for (int i = Math.Max(0, ctx.Hist.SampleIndex(from) - 1); i < h.Count; i++)
            {
                d.X.Add(h[i].T); a.Y.Add(h[i].GpuSrv); b.Y.Add(h[i].GpuOther);
            }
            d.S.Add(a); d.S.Add(b);
            return d;
        }

        ChartData VramData(DateTime from, DateTime to)
        {
            var p = Pal.Cur;
            var d = new ChartData();
            var a = new Series(ServerName, p.S1);
            var b = new Series(OtherName, p.S2);
            var h = ctx.Hist.Samples;
            for (int i = Math.Max(0, ctx.Hist.SampleIndex(from) - 1); i < h.Count; i++)
            {
                d.X.Add(h[i].T); a.Y.Add(h[i].VramSrv); b.Y.Add(h[i].VramOther);
            }
            d.S.Add(a); d.S.Add(b);
            d.RefValue = ctx.VramTotalGb;
            d.RefLabel = L.T("Kapazität ", "Capacity ") + ctx.VramTotalGb.ToString("N1", Ui.Cul) + " GB";
            cVram.FixedMax = Math.Ceiling(ctx.VramTotalGb / 4) * 4;
            return d;
        }

        ChartData SpeedData(DateTime from, DateTime to)
        {
            var cu = Ui.Cul;
            var d = new ChartData { Tips = new List<string>() };
            var s = new Series(L.T("Ausgabe", "Output"), Pal.Cur.S1);
            foreach (var r in ctx.Hist.Requests)
            {
                if (r.T < from) continue;
                d.X.Add(r.T);
                s.Y.Add(r.Decode);
                var sb = new StringBuilder();
                sb.Append(r.T.ToString("HH:mm:ss"));
                if (r.Count > 1) sb.Append(L.T("  (" + r.Count + " Anfragen, Werte der letzten)", "  (" + r.Count + " requests, values of the last)"));
                sb.Append(L.T("\nAusgabe:  ", "\nOutput:  ")).Append(r.Decode.ToString("N1", cu)).Append(" tok/s");
                sb.Append("\nPrompt:  ").Append(r.Prefill.ToString("N0", cu)).Append(" tok/s");
                if (!double.IsNaN(r.Acc) && (ctx.BackendMode != 0 || ctx.Cfg.Mtp > 0))
                    sb.Append(ctx.BackendMode != 0 ? L.T("\nDraft-Treffer:  ", "\nDraft acceptance:  ") : L.T("\nMTP-Treffer:  ", "\nMTP acceptance:  "))
                      .Append((r.Acc * 100).ToString("N0", cu)).Append(" %");
                sb.Append(L.T("\nTokens:  " + r.Gen.ToString("N0", cu) + " generiert, " + r.Prompt.ToString("N0", cu) + " Prompt",
                              "\nTokens:  " + r.Gen.ToString("N0", cu) + " generated, " + r.Prompt.ToString("N0", cu) + " prompt"));
                d.Tips.Add(sb.ToString());
            }
            d.S.Add(s);
            return d;
        }

        ChartData TokData(DateTime from, DateTime to)
        {
            var cu = Ui.Cul;
            double range = (to - from).TotalSeconds, bucket = 600;
            foreach (double c in new double[] { 10, 15, 30, 60, 120, 300, 600 }) if (range / c <= 40) { bucket = c; break; }
            long bt = (long)(bucket * TimeSpan.TicksPerSecond);
            long start = from.Ticks - from.Ticks % bt;
            int nb = (int)((to.Ticks - start) / bt) + 1;
            var gen = new long[nb];
            var prm = new long[nb];
            var cnt = new int[nb];
            foreach (var r in ctx.Hist.Requests)
            {
                if (r.T < from) continue;
                int i = (int)((r.T.Ticks - start) / bt);
                if (i < 0 || i >= nb) continue;
                gen[i] += r.Gen; prm[i] += r.Prompt; cnt[i] += Math.Max(1, r.Count);
            }
            var d = new ChartData { Tips = new List<string>(), BarSec = bucket };
            var s = new Series("Tokens", Pal.Cur.S1);
            for (int i = 0; i < nb; i++)
            {
                if (cnt[i] == 0) continue;
                var t0 = new DateTime(start + i * bt);
                d.X.Add(t0);
                double perMin = gen[i] / (bucket / 60.0);
                s.Y.Add(perMin);
                d.Tips.Add(t0.ToString("HH:mm:ss") + " – " + t0.AddSeconds(bucket).ToString("HH:mm:ss") +
                           "\n" + gen[i].ToString("N0", cu) + L.T(" Tokens generiert (", " tokens generated (") + perMin.ToString("N0", cu) + " /min)" +
                           "\n" + prm[i].ToString("N0", cu) + L.T(" Prompt-Tokens", " prompt tokens") +
                           "\n" + cnt[i] + (cnt[i] == 1 ? L.T(" Anfrage", " request") : L.T(" Anfragen", " requests")));
            }
            d.S.Add(s);
            return d;
        }

        // ---------------------------------------------------------------- refresh
        void Set(string key, string text) { if (values[key].Text != text) values[key].Text = text; }

        public void RefreshView()
        {
            if (IsDisposed) return;
            var c = ctx.Cfg;
            var p = Pal.Cur;
            var cu = Ui.Cul;
            header.Invalidate();
            int pid = ctx.Pid;
            bool running = pid > 0;
            btnStartStop.Text = running ? L.T("Stoppen", "Stop") : L.T("Starten", "Start");
            btnStartStop.Primary = !running;
            btnStartStop.Restyle();
            btnRestart.Enabled = running;
            btnMini.Selected = c.ShowMini;
            btnMini.Restyle();

            // Tiles
            var lr = ctx.Hist.LastRequest;
            double dec = ctx.Metric("qwen4_decode_tps_last"), pf = ctx.Metric("qwen4_prefill_tps_last"), acc = ctx.Metric("qwen4_mtp_acceptance_ratio");
            if (lr != null) { dec = lr.Decode; pf = lr.Prefill; acc = lr.Acc; }
            double avgDec, avgAcc;
            int avgN;
            ctx.Hist.Averages(20, out avgDec, out avgAcc, out avgN);
            tOut.Value = dec > 0 ? dec.ToString("N0", cu) : "–";
            tOut.Unit = "tok/s";
            tOut.Sub = lr != null ? Ui.Ago(lr.T) + (avgN > 1 ? " · Ø " + avgDec.ToString("N0", cu) + L.T(" (letzte ", " (last ") + avgN + ")" : "")
                     : dec > 0 ? L.T("letzte Anfrage", "last request") : L.T("noch keine Anfrage", "no request yet");
            tPrompt.Value = pf > 0 ? pf.ToString("N0", cu) : "–";
            tPrompt.Unit = "tok/s";
            tPrompt.Sub = lr != null ? "Tokens: " + lr.Prompt.ToString("N0", cu) + L.T(" rein · ", " in · ") + lr.Gen.ToString("N0", cu) + L.T(" raus", " out")
                        : L.T("letzte Anfrage", "last request");
            bool other = ctx.BackendMode != 0; // llama.cpp or Krater
            tMtp.Caption = other ? L.T("Draft-Trefferquote", "Draft acceptance") : L.T("MTP-Trefferquote", "MTP acceptance");
            if (other)
            {
                bool hasAcc = lr != null && !double.IsNaN(acc);
                tMtp.Value = hasAcc ? (acc * 100).ToString("N0", cu) : "–";
                tMtp.Unit = hasAcc ? "%" : "";
                tMtp.Sub = hasAcc ? ctx.Label + (avgN > 1 && !double.IsNaN(avgAcc) ? " · Ø " + (avgAcc * 100).ToString("N0", cu) + L.T(" % (letzte ", " % (last ") + avgN + ")" : "")
                         : ctx.KraterMode ? L.T("noch keine Anfrage", "no request yet")
                         : L.T("kein Draft-Modell (-md in den Zusatzargumenten)", "no draft model (-md in the extra arguments)");
            }
            else if (c.Mtp == 0) { tMtp.Value = L.T("aus", "off"); tMtp.Unit = ""; tMtp.Sub = L.T("MTP deaktiviert", "MTP disabled"); }
            else
            {
                tMtp.Value = dec > 0 ? (acc * 100).ToString("N0", cu) : "–";
                tMtp.Unit = "%";
                tMtp.Sub = "MTP " + c.Mtp + (avgN > 1 ? " · Ø " + (avgAcc * 100).ToString("N0", cu) + L.T(" % (letzte ", " % (last ") + avgN + ")" : "");
            }
            var s = ctx.Hist.LastFresh;
            bool hasGpu = s != null && !double.IsNaN(s.GpuSrv);
            tGpu.Value = hasGpu ? s.GpuSrv.ToString("N0", cu) : "–";
            tGpu.Unit = "%";
            tGpu.Sub = s != null && !double.IsNaN(s.GpuOther) ? L.T("andere Prozesse ", "other processes ") + s.GpuOther.ToString("N0", cu) + " %"
                     : running ? L.T("warte auf Messwerte…", "waiting for samples…") : L.T("Server läuft nicht", "server not running");
            tGpu.Meter = hasGpu ? s.GpuSrv / 100 : double.NaN;
            tGpu.MeterColor = p.S1;
            double vSrv = s != null ? s.VramSrv : double.NaN, vOth = s != null ? s.VramOther : double.NaN;
            double vUsed = (double.IsNaN(vSrv) ? 0 : vSrv) + (double.IsNaN(vOth) ? 0 : vOth);
            if (s == null || (double.IsNaN(vSrv) && double.IsNaN(vOth)))
            {
                double mu = ctx.Metric("qwen4_vram_used_mib");
                vUsed = double.IsNaN(mu) ? double.NaN : mu / 1024;
            }
            tVram.Value = double.IsNaN(vUsed) ? "–" : vUsed.ToString("N1", cu);
            tVram.Unit = "/ " + ctx.VramTotalGb.ToString("N1", cu) + " GB";
            tVram.Sub = !double.IsNaN(vSrv) ? L.T("Server ", "server ") + vSrv.ToString("N1", cu) + L.T(" GB · andere ", " GB · other ") + Ui.N(vOth, "N1") + " GB"
                      : !double.IsNaN(vOth) ? L.T("andere Prozesse ", "other processes ") + vOth.ToString("N1", cu) + " GB" : "";
            tVram.Meter = double.IsNaN(vUsed) ? double.NaN : vUsed / ctx.VramTotalGb;
            tVram.MeterColor = vUsed / ctx.VramTotalGb > 0.96 ? p.Warn : p.S1;
            foreach (var t in new[] { tOut, tPrompt, tMtp, tGpu, tVram }) t.Invalidate();

            if (page == 0) { cGpu.Invalidate(); cSpeed.Invalidate(); cVram.Invalidate(); cTok.Invalidate(); }
            else if (page == 1) RefreshDetails(pid, s, lr, avgDec, avgAcc, avgN);
            else
            {
                string tail = ctx.LogTailText(200);
                if (logBox.Text != tail)
                {
                    logBox.Text = tail;
                    logBox.SelectionStart = logBox.TextLength;
                    logBox.ScrollToCaret();
                }
            }
        }

        void RefreshDetails(int pid, Sample s, ReqPoint lr, double avgDec, double avgAcc, int avgN)
        {
            var c = ctx.Cfg;
            var cu = Ui.Cul;
            string word;
            Color col;
            ctx.StateLook(out word, out col);
            string st = ctx.StateText;
            Set("state", word + (string.IsNullOrEmpty(st) ? "" : " – " + st));
            values["state"].ForeColor = col;
            bool llama = ctx.LlamaMode, krater = ctx.KraterMode, other = llama || krater;
            Set("backend", krater ? "Krater (basalt.exe)" : llama ? L.T("llama.cpp (llama-server)", "llama.cpp (llama-server)") : L.T("Qwen4 Engine (qwen4_hip_server)", "Qwen4 Engine (qwen4_hip_server)"));
            Set("api", c.ApiUrl + L.T("   (Modell-ID: ", "   (model id: ") + c.RunAlias + ")");
            string mf = ctx.Pid > 0 && ctx.ActiveModel != null ? ctx.ActiveModel : ModelPath.Resolve(c.RunModel, c.ModelExt);
            Set("model", mf == null ? c.RunModel + L.T("  (kein Modell gefunden)", "  (no model found)")
                       : string.Equals(mf, c.RunModel, StringComparison.OrdinalIgnoreCase) ? mf : c.RunModel + "  →  " + Path.GetFileName(mf));
            Set("exe", c.RunExe);
            Set("ctx", c.Ctx.ToString("N0", cu) + L.T(" Tokens / ", " tokens / ") + c.Kv);
            Set("mtp", krater ? L.T("– (Krater: eigener DFlash-Drafter im Modellpaket)", "– (Krater: its own DFlash drafter in the model pack)")
                : llama ? L.T("– (nur Qwen4 Engine; llama.cpp: Draft-Modell per -md in den Zusatzargumenten)",
                                   "– (Qwen4 engine only; llama.cpp: draft model via -md in the extra arguments)")
                : c.Mtp == 0 ? L.T("aus", "off")
                : L.T(c.Mtp + " Draft-Token(s)" + (c.Mtp == 1 ? " (empfohlen)" : "") + ", Draft-Vokabular ",
                      c.Mtp + " draft token(s)" + (c.Mtp == 1 ? " (recommended)" : "") + ", draft vocabulary ") + c.DraftVocab.ToString("N0", cu));
            Set("reasoning", (c.Reasoning ? L.T("standardmäßig an", "on by default") : L.T("standardmäßig aus", "off by default")) +
                             (other ? "" : c.ReasoningPreserve ? L.T(", frühere Turns behalten", ", earlier turns kept") : L.T(", nur aktueller Turn", ", current turn only")));
            Set("vision", krater ? KraterVisionText(c) : VisionText(c, llama, pid));
            Set("pid", pid > 0 ? pid + " / " + Ui.Dur(DateTime.Now - ctx.StartedAt) : "–");
            Set("load", ctx.LoadSeconds > 0 ? ctx.LoadSeconds.ToString("0") + " s" : (ctx.State == ServerState.Starting ? L.T("läuft…", "running…") : "–"));
            double used = ctx.Metric("qwen4_vram_used_mib"), free = ctx.Metric("qwen4_vram_free_mib");
            string vram = double.IsNaN(used) ? "–"
                : string.Format(cu, L.T("{0:N1} GB belegt, {1:N1} GB frei (Gerät)", "{0:N1} GB used, {1:N1} GB free (device)"), used / 1024, free / 1024);
            if (s != null && !double.IsNaN(s.VramSrv))
                vram += string.Format(cu, L.T("  ·  laut Windows: Server {0:N2} GB, andere Prozesse {1:N2} GB",
                                               "  ·  per Windows: server {0:N2} GB, other processes {1:N2} GB"), s.VramSrv, s.VramOther);
            double budget = ctx.Metric("qwen4_vram_budget_mib"), local = ctx.Metric("qwen4_vram_local_mib");
            if (!double.IsNaN(budget) && !double.IsNaN(local) && ctx.VramHint == null)
                vram += string.Format(cu, L.T("  ·  Reserve bis zum Auslagern {0:N1} GB", "  ·  headroom before spilling {0:N1} GB"), Math.Max(0, budget - local) / 1024);
            if (ctx.VramHint != null) vram += Environment.NewLine + ctx.VramHint;
            Set("vram", vram);
            values["vram"].ForeColor = ctx.VramHint != null ? Pal.Cur.Warn : Pal.Cur.Ink;
            long ram = ctx.ServerRamBytes;
            Set("ram", ram > 0 ? (ram / 1073741824.0).ToString("N1", cu) + " GB" : "–");
            Set("cpu", s != null && !double.IsNaN(s.Cpu) ? s.Cpu.ToString("N1", cu) + " %" : "–");
            var ag = ctx.ActiveGpu;
            Set("gpu", (ag != null ? ag.Label + (Settings.IsAutoGpu(c.Gpu) ? L.T(" (automatisch)", " (auto)") : "") + " · "
                                   : (Settings.IsAutoGpu(c.Gpu) ? "" : "HIP " + c.Gpu + " · ")) +
                (s != null && !double.IsNaN(s.GpuOther)
                ? L.T("Server ", "server ") + Ui.N(s.GpuSrv, "N0") + L.T(" %, andere Prozesse ", " %, other processes ") + s.GpuOther.ToString("N0", cu) + " %"
                : L.T("– (Leistungsindikatoren noch nicht verfügbar)", "– (performance counters not available yet)")));
            double req = ctx.Metric("qwen4_requests_total"), gen = ctx.Metric("qwen4_tokens_generated_total"), pr = ctx.Metric("qwen4_prompt_tokens_total");
            Set("req", Ui.N(req, "N0"));
            Set("gen", Ui.N(gen, "N0"));
            Set("prompt", Ui.N(pr, "N0"));
            Set("kvreuse", CacheText(pr));
            Set("draftx", DraftExtraText(gen));
            string accName = other ? L.T("Draft-Treffer", "draft acceptance") : L.T("MTP-Treffer", "MTP acceptance");
            string mtpLast = lr != null && !double.IsNaN(lr.Acc) && (other || c.Mtp > 0) ? string.Format(cu, " · {0} {1:N0} %", accName, lr.Acc * 100) : "";
            Set("last", lr == null ? "–" : string.Format(cu, L.T("{0:HH:mm:ss} ({1}): {2:N1} tok/s Ausgabe · {3:N0} tok/s Prompt{4} · {5:N0} + {6:N0} Tokens",
                                                                 "{0:HH:mm:ss} ({1}): {2:N1} tok/s output · {3:N0} tok/s prompt{4} · {5:N0} + {6:N0} tokens"),
                lr.T, Ui.Ago(lr.T), lr.Decode, lr.Prefill, mtpLast, lr.Prompt, lr.Gen));
            string mtpAvg = !double.IsNaN(avgAcc) && (other || c.Mtp > 0) ? string.Format(cu, " · {0} {1:N0} %", accName, avgAcc * 100) : "";
            Set("avg", avgN == 0 ? "–" : string.Format(cu, L.T("{0:N1} tok/s Ausgabe{1} ({2} Anfragen)", "{0:N1} tok/s output{1} ({2} requests)"), avgDec, mtpAvg, avgN));
            Set("cmd", ctx.ActiveCmd ?? Settings.Quote(c.RunExe) + " " + c.BuildArgs());
        }

        static string KraterVisionText(Settings c)
        {
            return c.KraterVision == "off" ? L.T("aus", "off")
                 : L.T("GPU (VRAM), wird nur für Bilder geladen", "GPU (VRAM), loaded only for images");
        }

        // Image input: where the encoder runs (engine: /metrics qwen4_vision_device 0 off / 1 CPU / 2 GPU).
        string VisionText(Settings c, bool llama, int pid)
        {
            string mode = llama ? c.LlamaVision : c.Vision;
            if (mode == "off") return L.T("aus", "off");
            string mm = llama ? c.LlamaMmproj() : c.EngineMmproj();
            if (mm == null && !(!llama && (c.ExtraArgs ?? "").IndexOf("--mmproj", StringComparison.OrdinalIgnoreCase) >= 0))
                return L.T("aus – kein mmproj-*.gguf neben dem Modell", "off – no mmproj-*.gguf next to the model");
            string file = mm != null ? Path.GetFileName(mm) + " · " : "";
            string gpu = L.T("GPU (VRAM)", "GPU (VRAM)"), cpu = L.T("CPU (RAM)", "CPU (RAM)");
            string full = L.T(" – VRAM zu voll für die GPU", " – VRAM too full for the GPU");
            if (llama)
            {
                if (pid <= 0) return file + (mode == "gpu" ? gpu : cpu);
                return file + (ctx.VisionFellBack ? cpu + full : c.LlamaVisionOnGpu ? gpu : cpu);
            }
            double d = ctx.Metric("qwen4_vision_device");
            if (pid <= 0 || double.IsNaN(d)) return file + (mode == "gpu" ? gpu : cpu);
            if (d >= 2) return file + gpu;
            if (d >= 1) return file + cpu + (mode == "gpu" ? full : "");
            return L.T("aus – Projektor nicht geladen (Server-Log)", "off – projector not loaded (server log)");
        }

        // Prompt time a number of tokens would have cost, at the server's average prefill rate ("" if unknown).
        string PrefillTime(double tokens)
        {
            double tps = ctx.Metric("qwen4_prefill_tps_avg");
            if (double.IsNaN(tps) || tps <= 0 || double.IsNaN(tokens) || tokens <= 0) return "";
            return "≈ " + Ui.Dur(TimeSpan.FromSeconds(tokens / tps));
        }

        // KV-cache reuse: a follow-up request (continued conversation) only has to process the new part of the prompt
        // if it extends the cached history token for token. The server realigns token splits that differ but mean the
        // same text (since 2026-12-18); before, such requests read the whole history again.
        string CacheText(double promptTotal)
        {
            var cu = Ui.Cul;
            if (ctx.KraterMode) return L.T("– (nur Qwen4 Engine; Krater nutzt seinen Cache selbst, die „Prompt-Tokens“ zählen nur neu verarbeitete)",
                                           "– (Qwen4 engine only; Krater reuses its cache itself, \"prompt tokens\" count only newly processed ones)");
            if (ctx.LlamaMode) return L.T("– (nur Qwen4 Engine; llama.cpp nutzt den Cache selbst, die „Prompt-Tokens“ zählen nur neu verarbeitete)",
                                         "– (Qwen4 engine only; llama.cpp reuses its cache itself, \"prompt tokens\" count only newly processed ones)");
            double reused = ctx.Metric("qwen4_prompt_tokens_reused_total");
            if (ctx.Metrics == null) return "–";
            if (double.IsNaN(reused)) return L.T("– (Server zu alt für diese Anzeige)", "– (server too old for this display)");
            if (double.IsNaN(promptTotal) || promptTotal <= 0) return L.T("noch keine Anfragen", "no requests yet");
            double fu = ctx.Metric("qwen4_followup_requests_total"), ok = ctx.Metric("qwen4_reuse_requests_total");
            double miss = ctx.Metric("qwen4_reuse_miss_requests_total"), missTok = ctx.Metric("qwen4_reuse_miss_tokens_total");
            double ra = ctx.Metric("qwen4_realigned_requests_total"), raTok = ctx.Metric("qwen4_realigned_tokens_total");
            var sb = new StringBuilder();
            string saved = PrefillTime(reused);
            sb.Append(string.Format(cu, L.T("{0:N0} % der Prompt-Tokens kamen aus dem Cache ({1:N0} von {2:N0})",
                                            "{0:N0} % of the prompt tokens came from the cache ({1:N0} of {2:N0})"),
                100 * reused / promptTotal, reused, promptTotal));
            if (saved != "") sb.Append(L.T(" · " + saved + " Prompt-Verarbeitung gespart", " · " + saved + " of prompt processing saved"));
            if (fu > 0)
            {
                sb.Append(Environment.NewLine).Append(string.Format(cu, L.T("Folgeanfragen: {0:N0} von {1:N0} haben den Cache genutzt",
                                                                            "Follow-up requests: {0:N0} of {1:N0} used the cache"), ok, fu));
                if (miss > 0)
                    sb.Append(string.Format(cu, L.T(" · {0:N0} mussten den Verlauf neu einlesen ({1:N0} Tokens{2}), weil er nicht mehr Token für Token zum Cache passte (Details: Server-Ausgabe, Zeilen „[reuse] miss“)",
                                                    " · {0:N0} had to read the history again ({1:N0} tokens{2}) because it no longer matched the cache token for token (details: server output, lines \"[reuse] miss\")"),
                        miss, missTok, PrefillTime(missTok) == "" ? "" : ", " + PrefillTime(missTok)));
            }
            if (ra > 0)
                sb.Append(Environment.NewLine).Append(string.Format(cu, L.T(
                    "Davon nur dank Token-Abgleich möglich: {0:N0} Anfragen ({1:N0} Tokens{2}). Gleicher Text, aber anders in Tokens zerlegt als vom Modell erzeugt – früher hätte der Server dann den ganzen Verlauf neu eingelesen.",
                    "Only possible thanks to token realignment: {0:N0} requests ({1:N0} tokens{2}). Same text, but split into tokens differently than the model generated it – before, the server read the whole history again."),
                    ra, raTok, PrefillTime(raTok) == "" ? "" : ", " + PrefillTime(raTok)));
            return sb.ToString();
        }

        // Prompt-aware draft vocabulary: the MTP draft head knows the 48K most common tokens plus up to 1024 rarer tokens
        // taken from the current prompt (identifiers, German words, ...). Each accepted extra draft is a token that the
        // small vocabulary could not have proposed.
        string DraftExtraText(double genTotal)
        {
            var cu = Ui.Cul;
            if (ctx.BackendMode != 0) return L.T("– (nur Qwen4 Engine)", "– (Qwen4 engine only)");
            if (ctx.Cfg.Mtp == 0) return L.T("– (MTP aus)", "– (MTP off)");
            double xa = ctx.Metric("qwen4_draft_extra_accepted_total"), xp = ctx.Metric("qwen4_draft_extra_proposed_total");
            if (ctx.Metrics == null) return "–";
            if (double.IsNaN(xa)) return L.T("– (Server zu alt für diese Anzeige)", "– (server too old for this display)");
            if (xp <= 0) return L.T("noch keine (greift bei Tokens außerhalb des 48K-Draft-Vokabulars, die im Prompt vorkommen)",
                                    "none yet (applies to tokens outside the 48K draft vocabulary that occur in the prompt)");
            double da = ctx.Metric("qwen4_draft_accepted_total");
            string s = string.Format(cu, L.T("{0:N0} von {1:N0} Drafts angenommen, die das 48K-Vokabular nicht kennt (Bezeichner, deutsche Wörter, …)",
                                             "{0:N0} of {1:N0} drafts accepted that the 48K vocabulary doesn't know (identifiers, non-English words, …)"), xa, xp);
            if (!double.IsNaN(genTotal) && genTotal > 0)
                s += string.Format(cu, L.T(" = {0:N1} % aller erzeugten Tokens", " = {0:N1} % of all generated tokens"), 100 * xa / genTotal);
            if (!double.IsNaN(da) && da > 0)
                s += string.Format(cu, L.T(" bzw. {0:N1} % der angenommenen Drafts", ", {0:N1} % of the accepted drafts"), 100 * xa / da);
            return s;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Mini widget: small always-on-top window for the desktop (drag to move, double-click = status, right-click = menu)
    // ---------------------------------------------------------------------------------------------------------------
    sealed class MiniForm : Form
    {
        readonly TrayContext ctx;
        readonly System.Windows.Forms.Timer timer;
        readonly ToolStripMenuItem miStart, miStop, miOpacity;
        Point downAt;
        bool down, dwmRound;

        public MiniForm(TrayContext ctx)
        {
            this.ctx = ctx;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Font = Fx.Base;
            Text = "Tokenkessel Mini";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Pal.Cur.Surface;
            Size = new Size(Ui.D(300), Ui.D(94));
            Location = InitialLocation();
            Opacity = Math.Max(30, Math.Min(100, ctx.Cfg.MiniOpacity)) / 100.0;

            var cm = new ContextMenuStrip { Renderer = new MenuRenderer() };
            var miStatus = new ToolStripMenuItem(L.T("Statusfenster öffnen", "Open status window"), null, delegate { ctx.ShowStatus(); });
            miStatus.Font = new Font(miStatus.Font, FontStyle.Bold);
            miStart = new ToolStripMenuItem(L.T("Server starten", "Start server"), null, delegate { ctx.StartServer(); Invalidate(); });
            miStop = new ToolStripMenuItem(L.T("Server stoppen", "Stop server"), null, delegate { ctx.StopServer(true); Invalidate(); });
            miOpacity = new ToolStripMenuItem(L.T("Deckkraft", "Opacity"));
            foreach (int o in new[] { 100, 90, 80, 70, 60, 50 })
            {
                int v = o;
                miOpacity.DropDownItems.Add(new ToolStripMenuItem(o + " %", null, delegate { ctx.SetMiniOpacity(v); }) { Tag = v });
            }
            cm.Items.Add(miStatus);
            cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add(miStart);
            cm.Items.Add(miStop);
            cm.Items.Add(new ToolStripMenuItem(L.T("API-URL kopieren", "Copy API URL"), null, delegate { ctx.CopyUrl(); }));
            cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add(miOpacity);
            cm.Items.Add(new ToolStripMenuItem(L.T("Einstellungen…", "Settings…"), null, delegate { ctx.ShowSettings(); }));
            cm.Items.Add(new ToolStripMenuItem(L.T("Mini-Anzeige ausblenden", "Hide mini widget"), null, delegate { ctx.SetMiniVisible(false); }));
            cm.Opening += delegate
            {
                bool running = ctx.Pid > 0;
                miStart.Enabled = !running;
                miStop.Enabled = running;
                foreach (ToolStripMenuItem it in miOpacity.DropDownItems) it.Checked = (int)it.Tag == ctx.Cfg.MiniOpacity;
            };
            ContextMenuStrip = cm;

            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += delegate { Invalidate(); };
            timer.Start();
            FormClosed += delegate { timer.Stop(); timer.Dispose(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: not in Alt+Tab
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            dwmRound = Ui.RoundCorners(this);
        }

        Point InitialLocation()
        {
            var c = ctx.Cfg;
            if (c.MiniX != int.MinValue && c.MiniY != int.MinValue)
            {
                var r = new Rectangle(c.MiniX, c.MiniY, Width, Height);
                foreach (var scr in Screen.AllScreens)
                {
                    var i = Rectangle.Intersect(scr.WorkingArea, r);
                    if (i.Width >= Ui.D(60) && i.Height >= Ui.D(40)) return r.Location;
                }
            }
            var wa = Screen.PrimaryScreen.WorkingArea;
            return new Point(wa.Right - Width - Ui.D(16), wa.Bottom - Height - Ui.D(16));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { down = true; downAt = e.Location; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!down) return;
            var ds = SystemInformation.DragSize;
            if (Math.Abs(e.X - downAt.X) > ds.Width || Math.Abs(e.Y - downAt.Y) > ds.Height)
            {
                down = false;
                Native.ReleaseCapture();
                Native.SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, (IntPtr)2 /* HTCAPTION */, IntPtr.Zero);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down = false; }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button == MouseButtons.Left) ctx.ShowStatus();
        }

        // After dragging: snap to the work-area edges and remember the position.
        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            var wa = Screen.FromRectangle(Bounds).WorkingArea;
            int m = Ui.D(8), th = Ui.D(24);
            int x = Left, y = Top;
            if (Math.Abs(x - wa.Left) < th) x = wa.Left + m;
            if (Math.Abs(wa.Right - (x + Width)) < th) x = wa.Right - Width - m;
            if (Math.Abs(y - wa.Top) < th) y = wa.Top + m;
            if (Math.Abs(wa.Bottom - (y + Height)) < th) y = wa.Bottom - Height - m;
            x = Math.Max(wa.Left, Math.Min(x, wa.Right - Width));
            y = Math.Max(wa.Top, Math.Min(y, wa.Bottom - Height));
            Location = new Point(x, y);
            ctx.SaveMiniPos(Location);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = Pal.Cur;
            var cu = Ui.Cul;
            var g = e.Graphics;
            g.Clear(p.Surface);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (!dwmRound) using (var pen = new Pen(p.Axis)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

            string word;
            Color col;
            ctx.StateLook(out word, out col);
            int pad = Ui.D(12);
            string name = ctx.Label;
            var ts = Ui.Measure(g, name, Fx.Title);
            float dot = Ui.Df(9);
            using (var b = new SolidBrush(col)) g.FillEllipse(b, pad, pad + ts.Height / 2f - dot / 2, dot, dot);
            int x = pad + Ui.D(15);
            Ui.Text(g, name, Fx.Title, x, pad, p.Ink);
            string state = word;
            if (ctx.State == ServerState.Starting) state += " " + (int)(DateTime.Now - ctx.StartedAt).TotalSeconds + " s";
            Ui.Text(g, "·  " + state, Fx.Small, x + ts.Width + Ui.D(6), pad + Ui.D(2), p.Ink2);

            // Big number: output speed of the last request.
            var lr = ctx.Hist.LastRequest;
            double dec = lr != null ? lr.Decode : ctx.Metric("qwen4_decode_tps_last");
            string val = dec > 0 ? dec.ToString("N0", cu) : "–";
            var us = Ui.Measure(g, "tok/s", Fx.Small);
            var vs = Ui.Measure(g, val, Fx.Mini);
            int vx = Width - pad - us.Width;
            Ui.Text(g, "tok/s", Fx.Small, vx, pad + vs.Height - us.Height - Ui.D(6), p.Ink2);
            Ui.Text(g, val, Fx.Mini, vx - Ui.D(3) - vs.Width, pad - Ui.D(6), p.Ink);

            // Second line: GPU and VRAM, or the error detail.
            var s = ctx.Hist.LastFresh;
            string l2;
            if (ctx.State == ServerState.Error) l2 = ctx.StateText;
            else
            {
                double vUsed = double.NaN;
                if (s != null && !(double.IsNaN(s.VramSrv) && double.IsNaN(s.VramOther)))
                    vUsed = (double.IsNaN(s.VramSrv) ? 0 : s.VramSrv) + (double.IsNaN(s.VramOther) ? 0 : s.VramOther);
                l2 = "GPU " + (s != null && !double.IsNaN(s.GpuSrv) ? s.GpuSrv.ToString("N0", cu) + " %" : "–") +
                     "   VRAM " + (double.IsNaN(vUsed) ? "–" : vUsed.ToString("N1", cu)) + " / " + ctx.VramTotalGb.ToString("N1", cu) + " GB";
            }
            var l2r = new Rectangle(pad, pad + ts.Height + Ui.D(5), Width - 2 * pad, Ui.D(18));
            // GPU temperature, right-aligned: blue below 50 °C, yellow 50–84 °C, red from 85 °C.
            if (ctx.State != ServerState.Error)
            {
                double tc = s != null ? s.TempC : double.NaN;
                string tt = double.IsNaN(tc) ? "– °C" : tc.ToString("N0", cu) + " °C";
                Color tcol = double.IsNaN(tc) ? p.Ink2
                           : tc >= 85 ? p.Crit
                           : tc >= 50 ? (p.Dark ? p.Warn : Color.FromArgb(0xb0, 0x76, 0x00)) // darker amber stays readable on light
                           : (p.Dark ? Color.FromArgb(0x4c, 0xa3, 0xff) : Color.FromArgb(0x1f, 0x6f, 0xd6));
                var tsz = Ui.Measure(g, tt, Fx.Small);
                Ui.TextIn(g, tt, Fx.Small, new Rectangle(l2r.Right - tsz.Width, l2r.Top, tsz.Width, l2r.Height), tcol, 0);
                l2r.Width -= tsz.Width + Ui.D(8);
            }
            Ui.TextIn(g, l2, Fx.Small, l2r, ctx.State == ServerState.Error ? p.Crit : p.Ink2, 0);

            // Sparkline: server GPU utilisation over the last 3 minutes.
            var r = new Rectangle(pad, Height - pad - Ui.D(20), Width - 2 * pad, Ui.D(20));
            using (var pen = new Pen(p.Grid)) g.DrawLine(pen, r.Left, r.Bottom + 0.5f, r.Right, r.Bottom + 0.5f);
            DateTime now = DateTime.Now, from = now.AddSeconds(-180);
            var h = ctx.Hist.Samples;
            var run = new List<PointF>();
            DateTime prevT = DateTime.MinValue;
            Action flush = () =>
            {
                if (run.Count >= 2)
                {
                    var poly = new List<PointF>(run) { new PointF(run[run.Count - 1].X, r.Bottom), new PointF(run[0].X, r.Bottom) };
                    using (var b = new SolidBrush(Color.FromArgb(70, p.S1))) g.FillPolygon(b, poly.ToArray());
                    using (var pen = new Pen(p.S1, Math.Max(1.5f, Ui.Df(1.5f))) { LineJoin = LineJoin.Round }) g.DrawLines(pen, run.ToArray());
                }
                run.Clear();
            };
            for (int i = Math.Max(0, ctx.Hist.SampleIndex(from) - 1); i < h.Count; i++)
            {
                double v = h[i].GpuSrv;
                if (double.IsNaN(v) || (run.Count > 0 && (h[i].T - prevT).TotalSeconds > 7)) flush();
                prevT = h[i].T;
                if (double.IsNaN(v)) continue;
                float px = r.Left + (float)((h[i].T - from).TotalSeconds / 180.0) * r.Width;
                run.Add(new PointF(Math.Max(r.Left, px), r.Bottom - (float)(Math.Min(100, v) / 100.0) * r.Height));
            }
            flush();
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Settings dialog
    // ---------------------------------------------------------------------------------------------------------------
    sealed class SettingsForm : Form
    {
        readonly TrayContext ctx;
        readonly TextBox tbExe, tbModel, tbHost, tbAlias, tbExtra, tbOllama, tbTemp, tbTopP, tbTopK, tbMinP, tbPres, tbPreview;
        readonly NumericUpDown nuPort, nuDraft, nuMargin, nuOpacity;
        readonly ComboBox cbCtx, cbMtp, cbKv, cbTheme, cbLang, cbGpu, cbBackend;
        readonly CheckBox ckReason, ckPreserve, ckAutoload, ckWinStart, ckMini;
        readonly ComboBox cbVision;
        readonly Label lbVisionHint;
        static readonly string[] VisionModes = { "gpu", "cpu", "off" };
        readonly int[] perVision = new int[3];               // index in VisionModes
        // Krater has no CPU choice, so its list is shorter.
        static string[] VisionItems(int backend)
        {
            string off = L.T("aus", "off");
            return backend == 2 ? new[] { L.T("GPU (VRAM), nur bei Bildern", "GPU (VRAM), only for images"), off }
                : new[] { L.T("GPU (VRAM) – CPU, wenn der VRAM voll ist", "GPU (VRAM) – CPU if the VRAM is full"), L.T("CPU (RAM) – kein VRAM", "CPU (RAM) – no VRAM"), off };
        }
        int VisionSelected
        {
            get { int i = Math.Max(0, cbVision.SelectedIndex); return i > 0 && i == cbVision.Items.Count - 1 ? 2 : i; }
        }
        readonly Label lbErr, lbModelHint, lbGpuHint, lbExeHint, lbExtraHint;
        // Program, model, model ID and extra arguments of each backend: the text boxes show the selected backend's values,
        // the other backends' are kept here (index as in Settings.Backends: 0 = engine, 1 = llama.cpp, 2 = Krater).
        readonly string[][] perBackend = { new string[4], new string[4], new string[4] };
        int shownBackend = -1;
        bool switching;
        string gpuErr;
        readonly List<string> gpuValues = new List<string>(); // cbGpu item → Gpu setting ("auto", "0", "1", ...)
        List<HipDevice> gpuDevs;                              // null = GPU list not (yet) available
        bool gpuProbed;
        static readonly string[] Themes = { "auto", "dark", "light" };
        static readonly string[] Languages = { "auto", "de", "en" };

        public SettingsForm(TrayContext ctx)
        {
            this.ctx = ctx;
            var p = Pal.Cur;
            Text = L.T("Tokenkessel – Einstellungen", "Tokenkessel – Settings");
            AutoScaleMode = AutoScaleMode.None;
            Font = Fx.Base;
            BackColor = p.Plane;
            ForeColor = p.Ink;
            Icon = ctx.WindowIcon;
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = false;
            var wa = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(Math.Min(Ui.D(1060), wa.Width - Ui.D(40)), Math.Min(Ui.D(900), wa.Height - Ui.D(60)));
            MinimumSize = new Size(Math.Min(Ui.D(700), wa.Width), Math.Min(Ui.D(420), wa.Height));

            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(Ui.D(22), Ui.D(6), Ui.D(22), Ui.D(10)), BackColor = p.Plane };
            var cols = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 1, BackColor = p.Plane };
            cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            var Lg = NewGrid();
            var Rg = NewGrid();
            Rg.Margin = new Padding(Ui.D(18), 0, 0, 0);
            cols.Controls.Add(Lg, 0, 0);
            cols.Controls.Add(Rg, 1, 0);

            Section(Lg, L.T("Server & Modell", "Server & model"));
            cbBackend = Cb(new[] { L.T("Qwen4 Engine (eigene HIP-Engine)", "Qwen4 Engine (own HIP engine)"),
                                   L.T("llama.cpp (llama-server)", "llama.cpp (llama-server)"),
                                   L.T("Krater (Test)", "Krater (experimental)") }, false);
            cbBackend.Width = Ui.D(330);
            Row(Lg, "Backend", cbBackend, null, L.T("Qwen4 Engine: nur Qwen4-35B-A3B UD-IQ4_XS · llama.cpp: jedes GGUF, das llama.cpp kann (z. B. Glimmer) · Krater: *.basalt-Pakete, zum Testen, nicht im Paket enthalten. Jedes Backend merkt sich Programm, Modell, Modell-ID und Zusatzargumente.",
                                                    "Qwen4 Engine: Qwen4-35B-A3B UD-IQ4_XS only · llama.cpp: any GGUF llama.cpp supports (e.g. Glimmer) · Krater: *.basalt packs, experimental, not included. Each backend keeps its own program, model, model ID and extra arguments."));
            tbExe = Tb(); lbExeHint = Row(Lg, L.T("Server-Programm", "Server program"), tbExe, Browse(tbExe, L.T("Server-Programm (*.exe)|*.exe", "Server program (*.exe)|*.exe")), "–");
            lbExeHint.MaximumSize = new Size(Ui.D(330), 0);
            tbModel = Tb();
            lbModelHint = Row(Lg, L.T("Modellordner", "Model folder"), tbModel, BrowseFolder(tbModel), "–");
            lbModelHint.MaximumSize = new Size(Ui.D(330), 0);
            cbGpu = Cb(new string[0], false);
            cbGpu.Width = Ui.D(330);
            lbGpuHint = Row(Lg, "GPU", cbGpu, null, L.T("GPUs werden gesucht …", "Looking for GPUs …"));
            // The GPU list comes from a child process (~1 s): fill it in when it arrives, keep the dialog responsive.
            Task.Run(() =>
            {
                string e;
                var list = GpuProbe.List(out e);
                for (int i = 0; i < 100 && !IsHandleCreated && !IsDisposed; i++) Thread.Sleep(50);
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (IsDisposed) return;
                        string keep = cbGpu.SelectedIndex >= 0 && cbGpu.SelectedIndex < gpuValues.Count ? gpuValues[cbGpu.SelectedIndex] : ctx.Cfg.Gpu;
                        gpuDevs = list; gpuProbed = true; gpuErr = e;
                        FillGpu(keep);
                        UpdateGpuHint();
                        UpdatePreview();
                    });
                }
                catch { } // dialog closed before the probe finished
            });
            tbHost = Tb(); Row(Lg, L.T("Adresse (Host)", "Address (host)"), tbHost, null,
                               L.T("127.0.0.1 = nur dieser PC · 0.0.0.0 = auch im Netzwerk erreichbar", "127.0.0.1 = this PC only · 0.0.0.0 = reachable from the network"));
            nuPort = Nu(1, 65535, 1); Row(Lg, "Port", nuPort, null, null);
            tbAlias = Tb(); Row(Lg, L.T("Modell-ID (Alias)", "Model ID (alias)"), tbAlias, null,
                                L.T("Name, den Clients unter /v1/models sehen und senden", "Name that clients see in /v1/models and send"));

            Section(Lg, "Engine");
            cbCtx = Cb(new[] { "32768", "65536", "131072", "262144" }, true);
            Row(Lg, L.T("Kontextlänge (Tokens)", "Context length (tokens)"), cbCtx, null,
                L.T("131072 = 128K (Standard); bis 262144 – mehr Kontext braucht mehr VRAM", "131072 = 128K (default); up to 262144 – more context needs more VRAM"));
            cbMtp = Cb(new[] { L.T("0 – aus", "0 – off"), L.T("1 – empfohlen", "1 – recommended"), "2", "3" }, false);
            Row(Lg, L.T("MTP (Draft-Tokens)", "MTP (draft tokens)"), cbMtp, null,
                L.T("Spekulatives Decoding; 1 ist mit Thinking am schnellsten", "Speculative decoding; 1 is fastest with thinking"));
            cbKv = Cb(new[] { L.T("q4_0 (Standard)", "q4_0 (default)"), L.T("q8_0 (genauer)", "q8_0 (more accurate)") }, false);
            Row(Lg, L.T("KV-Cache-Format", "KV cache format"), cbKv, null,
                L.T("q8_0: genauere Ausgabe, braucht bei 128K ~0,7 GB mehr VRAM. Passt es nicht, meldet das Statusfenster „VRAM voll“",
                    "q8_0: more accurate output, needs ~0.7 GB more VRAM at 128K. If it doesn't fit, the status window shows \"VRAM full\""));
            nuDraft = Nu(4096, 262144, 4096); Row(Lg, L.T("Draft-Vokabular", "Draft vocabulary"), nuDraft, null, null);
            nuMargin = Nu(0, 8192, 128); Row(Lg, L.T("VRAM-Reserve (MiB)", "VRAM margin (MiB)"), nuMargin, null, null);
            ckReason = Ck(L.T("Denken (Reasoning) standardmäßig an", "Thinking (reasoning) on by default")); RowCk(Lg, ckReason);
            ckPreserve = Ck(L.T("Reasoning früherer Turns behalten (bessere KV-Wiederverwendung)", "Keep reasoning of earlier turns (better KV cache reuse)")); RowCk(Lg, ckPreserve);
            cbVision = Cb(VisionItems(0), false);
            cbVision.Width = Ui.D(330);
            lbVisionHint = Row(Lg, L.T("Bildeingabe (Vision)", "Image input (vision)"), cbVision, null, "–");
            lbVisionHint.MaximumSize = new Size(Ui.D(330), 0);
            tbExtra = Tb(); lbExtraHint = Row(Lg, L.T("Zusätzliche Argumente", "Extra arguments"), tbExtra, null, "–");
            lbExtraHint.MaximumSize = new Size(Ui.D(330), 0);

            Section(Rg, L.T("Standard-Sampling", "Default sampling"));
            Hint(Rg, L.T("Gilt nur, wenn der Client keine eigenen Werte sendet. Leer = Server-Standard " +
                         "(Thinking laut Modellkarte: Temperatur 1,0 · top_p 0,95 · top_k 20 · min_p 0 · presence 0).",
                         "Used only when the client sends no values of its own. Empty = server default " +
                         "(thinking per model card: temperature 1.0 · top_p 0.95 · top_k 20 · min_p 0 · presence 0)."));
            tbTemp = Tb(); Row(Rg, L.T("Temperatur", "Temperature"), tbTemp, null, null);
            tbTopP = Tb(); Row(Rg, "top_p", tbTopP, null, null);
            tbTopK = Tb(); Row(Rg, "top_k", tbTopK, null, null);
            tbMinP = Tb(); Row(Rg, "min_p", tbMinP, null, null);
            tbPres = Tb(); Row(Rg, "presence_penalty", tbPres, null, null);

            Section(Rg, L.T("Tray & Anzeige", "Tray & display"));
            ckAutoload = Ck(L.T("Server beim Start des Trays automatisch laden", "Load the server when the tray starts")); RowCk(Rg, ckAutoload);
            ckWinStart = Ck(L.T("Tray mit Windows starten", "Start the tray with Windows")); RowCk(Rg, ckWinStart);
            ckMini = Ck(L.T("Mini-Anzeige auf dem Desktop (immer im Vordergrund)", "Desktop mini widget (always on top)")); RowCk(Rg, ckMini);
            nuOpacity = Nu(30, 100, 5); Row(Rg, L.T("Deckkraft Mini-Anzeige (%)", "Mini widget opacity (%)"), nuOpacity, null, null);
            cbLang = Cb(new[] { L.T("Automatisch (Windows-Sprache)", "Automatic (Windows language)"), "Deutsch", "English" }, false);
            Row(Rg, "Sprache / Language", cbLang, null, null);
            cbTheme = Cb(new[] { L.T("Automatisch (wie Windows)", "Automatic (like Windows)"), L.T("Dunkel", "Dark"), L.T("Hell", "Light") }, false);
            Row(Rg, L.T("Design", "Theme"), cbTheme, null, null);
            tbOllama = Tb(); Row(Rg, L.T("Ollama-Modell entladen", "Unload Ollama model"), tbOllama, null,
                                 L.T("vor dem Start per \"ollama stop\"; leer = nichts tun", "via \"ollama stop\" before starting; empty = do nothing"));

            var prevLabel = new Label { Text = L.T("Kommandozeile (Vorschau)", "Command line (preview)"), UseMnemonic = false, Font = Fx.Section, ForeColor = p.Ink,
                                        AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, Ui.D(16), 0, Ui.D(6)) };
            tbPreview = new TextBox
            {
                Multiline = true, ReadOnly = true, WordWrap = true, Dock = DockStyle.Top, Height = Ui.D(62), Font = Fx.Small,
                BackColor = p.Surface, ForeColor = p.Ink2, BorderStyle = BorderStyle.FixedSingle, ScrollBars = ScrollBars.Vertical
            };
            scroll.Controls.Add(tbPreview);
            scroll.Controls.Add(prevLabel);
            scroll.Controls.Add(cols);

            // Bottom bar
            var bar = new Panel { Dock = DockStyle.Bottom, Height = Ui.D(60), BackColor = p.Surface, Padding = new Padding(Ui.D(18), Ui.D(13), Ui.D(18), Ui.D(13)) };
            var right = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.RightToLeft, BackColor = p.Surface };
            var left = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = p.Surface };
            var btnSave = new FlatBtn(L.T("Speichern", "Save"), true);
            var btnCancel = new FlatBtn(L.T("Abbrechen", "Cancel"));
            var btnDefaults = new FlatBtn(L.T("Standardwerte", "Defaults"));
            var btnFile = new FlatBtn(L.T("settings.ini öffnen", "Open settings.ini"), false, true);
            btnSave.Click += delegate { SaveAndClose(); };
            btnCancel.Click += delegate { Close(); };
            btnDefaults.Click += delegate { Fill(Settings.Defaults(), ckWinStart.Checked); };
            btnFile.Click += delegate { ctx.OpenSettingsFile(); };
            right.Controls.AddRange(new Control[] { btnSave, btnCancel, btnDefaults });
            lbErr = new Label { AutoSize = true, UseMnemonic = false, ForeColor = p.Crit, Margin = new Padding(Ui.D(10), Ui.D(8), 0, 0) };
            left.Controls.Add(btnFile);
            left.Controls.Add(lbErr);
            bar.Controls.Add(left);
            bar.Controls.Add(right);

            Controls.Add(scroll);
            Controls.Add(bar);
            CancelButton = btnCancel;

            Fill(ctx.Cfg, ctx.IsAutostart());
            foreach (var tb in new[] { tbExe, tbModel, tbHost, tbAlias, tbExtra, tbTemp, tbTopP, tbTopK, tbMinP, tbPres }) tb.TextChanged += delegate { UpdatePreview(); };
            foreach (var nu in new[] { nuPort, nuDraft, nuMargin }) nu.ValueChanged += delegate { UpdatePreview(); };
            foreach (var cb in new[] { cbCtx, cbMtp, cbKv, cbGpu, cbVision }) { cb.TextChanged += delegate { UpdatePreview(); }; cb.SelectedIndexChanged += delegate { UpdatePreview(); }; }
            foreach (var ck in new[] { ckReason, ckPreserve }) ck.CheckedChanged += delegate { UpdatePreview(); };
            cbBackend.SelectedIndexChanged += delegate { ShowBackend(cbBackend.SelectedIndex); };
            Shown += delegate
            {
                Ui.DarkScrollbars(scroll);
                UpdatePreview();
                tbExe.Focus();
                tbExe.SelectionStart = tbExe.TextLength;
                tbPreview.SelectionLength = 0;
                scroll.AutoScrollPosition = new Point(0, 0);
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Ui.StyleWindow(this);
        }

        // ---------------------------------------------------------------- control factory
        static TableLayoutPanel NewGrid()
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, BackColor = Pal.Cur.Plane, Margin = new Padding(0) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.D(168)));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            return t;
        }

        static int NextRow(TableLayoutPanel t)
        {
            int r = t.Tag == null ? 0 : (int)t.Tag;
            t.Tag = r + 1;
            t.RowCount = r + 1;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            return r;
        }

        static void Section(TableLayoutPanel t, string title)
        {
            var l = new Label { Text = title, UseMnemonic = false, Font = Fx.Section, ForeColor = Pal.Cur.Ink, AutoSize = true, Margin = new Padding(0, Ui.D(16), 0, Ui.D(6)) };
            int r = NextRow(t);
            t.Controls.Add(l, 0, r);
            t.SetColumnSpan(l, 3);
        }

        static void Hint(TableLayoutPanel t, string text)
        {
            var l = new Label { Text = text, UseMnemonic = false, Font = Fx.Small, ForeColor = Pal.Cur.Ink2, AutoSize = true, MaximumSize = new Size(Ui.D(440), 0), Margin = new Padding(0, 0, 0, Ui.D(6)) };
            int r = NextRow(t);
            t.Controls.Add(l, 0, r);
            t.SetColumnSpan(l, 3);
        }

        static Label Row(TableLayoutPanel t, string label, Control c, Control extra, string hint)
        {
            int r = NextRow(t);
            var l = new Label { Text = label, UseMnemonic = false, AutoSize = true, ForeColor = Pal.Cur.Ink2, Anchor = AnchorStyles.Left, Margin = new Padding(0, Ui.D(6), Ui.D(8), Ui.D(6)) };
            t.Controls.Add(l, 0, r);
            t.Controls.Add(c, 1, r);
            if (extra == null) t.SetColumnSpan(c, 2); else t.Controls.Add(extra, 2, r);
            if (hint == null) return null;
            var h = new Label { Text = hint, UseMnemonic = false, Font = Fx.Small, ForeColor = Pal.Cur.Ink2, AutoSize = true, MaximumSize = new Size(Ui.D(280), 0), Margin = new Padding(Ui.D(3), 0, 0, Ui.D(6)) };
            int r2 = NextRow(t);
            t.Controls.Add(h, 1, r2);
            t.SetColumnSpan(h, 2);
            return h;
        }

        static void RowCk(TableLayoutPanel t, CheckBox c)
        {
            int r = NextRow(t);
            t.Controls.Add(c, 0, r);
            t.SetColumnSpan(c, 3);
        }

        static TextBox Tb()
        {
            var p = Pal.Cur;
            return new TextBox { BackColor = p.Raised, ForeColor = p.Ink, BorderStyle = BorderStyle.FixedSingle, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(Ui.D(3), Ui.D(4), Ui.D(3), Ui.D(4)) };
        }

        static NumericUpDown Nu(int min, int max, int inc)
        {
            var p = Pal.Cur;
            return new NumericUpDown { Minimum = min, Maximum = max, Increment = inc, BackColor = p.Raised, ForeColor = p.Ink, BorderStyle = BorderStyle.FixedSingle, Width = Ui.D(130), Anchor = AnchorStyles.Left, Margin = new Padding(Ui.D(3), Ui.D(4), Ui.D(3), Ui.D(4)) };
        }

        static ComboBox Cb(string[] items, bool editable)
        {
            var p = Pal.Cur;
            var c = new ComboBox
            {
                DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
                BackColor = p.Raised, ForeColor = p.Ink, Width = Ui.D(230), Anchor = AnchorStyles.Left, Margin = new Padding(Ui.D(3), Ui.D(4), Ui.D(3), Ui.D(4))
            };
            c.Items.AddRange(items);
            return c;
        }

        static CheckBox Ck(string text)
        {
            var p = Pal.Cur;
            var c = new CheckBox { Text = text, UseMnemonic = false, AutoSize = true, ForeColor = p.Ink, BackColor = p.Plane, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, Ui.D(5), 0, Ui.D(5)) };
            c.FlatAppearance.BorderColor = p.Axis;
            c.FlatAppearance.CheckedBackColor = p.Raised;
            return c;
        }

        Control Browse(TextBox target, string filter)
        {
            var b = new FlatBtn("…") { MinimumSize = new Size(Ui.D(36), Ui.D(28)), Anchor = AnchorStyles.Left, Margin = new Padding(Ui.D(2), Ui.D(2), 0, Ui.D(2)) };
            b.Click += delegate
            {
                using (var dlg = new OpenFileDialog { Filter = filter + L.T("|Alle Dateien (*.*)|*.*", "|All files (*.*)|*.*"), CheckFileExists = true })
                {
                    try
                    {
                        var dir = Path.GetDirectoryName(target.Text.Trim().Trim('"'));
                        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
                        dlg.FileName = Path.GetFileName(target.Text.Trim().Trim('"'));
                    }
                    catch { }
                    if (dlg.ShowDialog(this) == DialogResult.OK) target.Text = dlg.FileName;
                }
            };
            return b;
        }

        // Model: pick the folder (the server gets shard 1 of the GGUF inside, see ModelPath); a file typed in also works.
        Control BrowseFolder(TextBox target)
        {
            var b = new FlatBtn("…") { MinimumSize = new Size(Ui.D(36), Ui.D(28)), Anchor = AnchorStyles.Left, Margin = new Padding(Ui.D(2), Ui.D(2), 0, Ui.D(2)) };
            b.Click += delegate
            {
                if (KraterSelected) // one folder usually holds several packs: choose the file
                {
                    using (var fd = new OpenFileDialog { Filter = L.T("Krater-Modell (*.basalt)|*.basalt", "Krater model (*.basalt)|*.basalt") })
                    {
                        try
                        {
                            string cur = target.Text.Trim().Trim('"');
                            if (File.Exists(cur)) cur = Path.GetDirectoryName(cur);
                            if (Directory.Exists(cur)) fd.InitialDirectory = cur;
                        }
                        catch { }
                        if (fd.ShowDialog(this) == DialogResult.OK) target.Text = fd.FileName;
                    }
                    return;
                }
                using (var dlg = new FolderBrowserDialog
                {
                    Description = L.T("Ordner mit dem GGUF-Modell wählen (Unterordner werden durchsucht)",
                                      "Choose the folder with the GGUF model (subfolders are searched)"),
                    ShowNewFolderButton = false
                })
                {
                    try
                    {
                        string cur = target.Text.Trim().Trim('"');
                        if (File.Exists(cur)) cur = Path.GetDirectoryName(cur);
                        if (Directory.Exists(cur)) dlg.SelectedPath = cur;
                    }
                    catch { }
                    if (dlg.ShowDialog(this) == DialogResult.OK) target.Text = dlg.SelectedPath;
                }
            };
            return b;
        }

        void FillGpu(string setting)
        {
            cbGpu.Items.Clear();
            gpuValues.Clear();
            var auto = gpuDevs != null ? GpuProbe.PickAuto(gpuDevs, LlamaSelected) : null;
            cbGpu.Items.Add(L.T("Automatisch", "Automatic") + (auto != null ? "  (→ " + auto.Label + ")"
                : gpuDevs != null ? (LlamaSelected ? L.T("  (keine AMD-GPU gefunden)", "  (no AMD GPU found)") : L.T("  (keine gfx1100-GPU gefunden)", "  (no gfx1100 GPU found)")) : ""));
            gpuValues.Add("auto");
            if (gpuDevs != null)
                foreach (var d in gpuDevs) { cbGpu.Items.Add(d.Label); gpuValues.Add(d.Index.ToString(CultureInfo.InvariantCulture)); }
            string norm = Settings.NormGpu(setting);
            if (!gpuValues.Contains(norm))
            {
                cbGpu.Items.Add(norm + (gpuProbed ? L.T(": (nicht gefunden)", ": (not found)") : ""));
                gpuValues.Add(norm);
            }
            cbGpu.SelectedIndex = gpuValues.IndexOf(norm);
        }

        static decimal Clamp(NumericUpDown n, int v) { return Math.Max(n.Minimum, Math.Min(n.Maximum, v)); }

        bool LlamaSelected { get { return cbBackend.SelectedIndex == 1; } }
        bool KraterSelected { get { return cbBackend.SelectedIndex == 2; } }

        void UpdateGpuHint()
        {
            if (!gpuProbed) return;
            var list = gpuDevs;
            bool llama = LlamaSelected;
            lbGpuHint.Text = list == null ? L.T("GPU-Liste nicht verfügbar: ", "GPU list unavailable: ") + gpuErr
                : list.Count == 0 ? (llama ? L.T("Keine AMD-GPU gefunden – das Vulkan-Build von llama.cpp nimmt die GPU mit dem meisten Speicher", "No AMD GPU found – the Vulkan build of llama.cpp takes the GPU with the most memory") : L.T("Keine AMD-GPU gefunden (eGPU angesteckt?)", "No AMD GPU found (eGPU plugged in?)"))
                : llama ? L.T("Automatisch = GPU mit dem meisten Speicher. Vulkan-Build von llama.cpp (im Paket): der Tray übergibt --device VulkanN für diese GPU (außer --device steht in den Zusatzargumenten); HIP-Build: HIP_VISIBLE_DEVICES",
                              "Automatic = GPU with the most memory. Vulkan build of llama.cpp (in the package): the tray passes --device VulkanN for this GPU (unless --device is in the extra arguments); HIP build: HIP_VISIBLE_DEVICES")
                : GpuProbe.PickAuto(list) == null
                ? L.T("Keine unterstützte GPU: die Engine braucht gfx1100 (RX 7900 XTX/XT/GRE, PRO W7800/W7900)",
                      "No supported GPU: the engine needs gfx1100 (RX 7900 XTX/XT/GRE, PRO W7800/W7900)")
                : L.T("Automatisch = unterstützte AMD-GPU (gfx1100) mit dem meisten Speicher, als eGPU oder eingebaut; setzt HIP_VISIBLE_DEVICES",
                      "Automatic = supported AMD GPU (gfx1100) with the most memory, eGPU or built-in; sets HIP_VISIBLE_DEVICES");
        }

        // Shows backend b (index in Settings.Backends): keeps the text boxes of the previous one, loads b's values and
        // enables only the options b understands.
        void ShowBackend(int b)
        {
            if (b < 0) return;
            switching = true;
            if (shownBackend >= 0 && shownBackend != b)
            {
                perBackend[shownBackend] = new[] { tbExe.Text, tbModel.Text, tbAlias.Text, tbExtra.Text };
                perVision[shownBackend] = VisionSelected;
            }
            shownBackend = b;
            tbExe.Text = perBackend[b][0]; tbModel.Text = perBackend[b][1]; tbAlias.Text = perBackend[b][2]; tbExtra.Text = perBackend[b][3];
            cbVision.Items.Clear();
            cbVision.Items.AddRange(VisionItems(b));
            cbVision.SelectedIndex = perVision[b] == 2 ? cbVision.Items.Count - 1 : b == 2 ? 0 : perVision[b];
            switching = false;
            bool llama = b == 1, krater = b == 2;
            lbVisionHint.Text = krater
                ? L.T("Der Bild-Encoder steckt im Modellpaket. GPU: wird nur für Bilder in den VRAM geladen", "The image encoder is part of the model pack. GPU: loaded into VRAM only for images")
                : llama
                ? L.T("mmproj-*.gguf neben dem Modell. GPU: schneller (Glimmer ~3 s statt ~9 s pro Bild), braucht ~1,8 GB VRAM; ist der VRAM nach dem Laden voll, startet der Tray llama.cpp mit dem Encoder auf der CPU neu",
                      "mmproj-*.gguf next to the model. GPU: faster (Glimmer ~3 s instead of ~9 s per image), needs ~1.8 GB VRAM; if the VRAM is full after loading, the tray restarts llama.cpp with the encoder on the CPU")
                : L.T("mmproj-*.gguf neben dem Modell. GPU: schneller, braucht ~1,2 GB VRAM und nur, was nach dem Laden der Engine frei ist (bei 128K + q8_0 reicht es nicht, dann die CPU, ~1 s pro Bild)",
                      "mmproj-*.gguf next to the model. GPU: faster, needs ~1.2 GB VRAM and uses only what is free after the engine has loaded (not enough at 128K + q8_0, then the CPU, ~1 s per image)");
            foreach (Control c in new Control[] { cbMtp, nuDraft, nuMargin, ckPreserve }) c.Enabled = b == 0;
            lbExeHint.Text = krater
                ? L.T("bin\\basalt.exe in einem Krater-Ordner (github.com/syntstar/krater) mit .venv\\ und ROCm-Runtime (runtime\\ oder .rocm\\)",
                      "bin\\basalt.exe in a Krater folder (github.com/syntstar/krater) with .venv\\ and the ROCm runtime (runtime\\ or .rocm\\)")
                : llama
                ? L.T("llama-server.exe aus einem llama.cpp-Release (github.com/ggml-org/llama.cpp: win-hip-radeon oder win-vulkan, komplett entpacken). Neue Modelle wie Glimmer brauchen ein aktuelles Release.",
                      "llama-server.exe from a llama.cpp release (github.com/ggml-org/llama.cpp: win-hip-radeon or win-vulkan, unpack all files). New models like Glimmer need a recent release.")
                : L.T("qwen4_hip_server.exe", "qwen4_hip_server.exe");
            lbExtraHint.Text = krater
                ? L.T("werden unverändert an „basalt serve“ angehängt; --resident-experts und --ple-io nur bei Qwen4, für Glimmer entfernen",
                      "appended unchanged to \"basalt serve\"; --resident-experts and --ple-io only for Qwen4, remove them for Glimmer")
                : llama
                ? L.T("werden unverändert an llama-server angehängt, z. B. -md <Draft-Modell.gguf> (spekulatives Decoding) oder --mmproj <mmproj.gguf> (Bilder, braucht mehr VRAM)",
                      "appended unchanged to llama-server, e.g. -md <draft model.gguf> (speculative decoding) or --mmproj <mmproj.gguf> (images, needs more VRAM)")
                : L.T("werden unverändert an qwen4_hip_server angehängt", "appended unchanged to qwen4_hip_server");
            if (cbGpu.Items.Count > 0)
            {
                string keep = cbGpu.SelectedIndex >= 0 && cbGpu.SelectedIndex < gpuValues.Count ? gpuValues[cbGpu.SelectedIndex] : ctx.Cfg.Gpu;
                FillGpu(keep);
            }
            UpdateGpuHint();
            UpdatePreview();
        }

        // ---------------------------------------------------------------- data
        void Fill(Settings s, bool winStart)
        {
            perBackend[0] = new[] { s.ServerExe, s.Model, s.Alias, s.ExtraArgs };
            perBackend[1] = new[] { s.LlamaExe, s.LlamaModel, s.LlamaAlias, s.LlamaArgs };
            perBackend[2] = new[] { s.KraterExe, s.KraterModel, s.KraterAlias, s.KraterArgs };
            shownBackend = -1;
            tbHost.Text = s.Host;
            FillGpu(s.Gpu);
            nuPort.Value = Clamp(nuPort, s.Port);
            cbCtx.Text = s.Ctx.ToString(CultureInfo.InvariantCulture);
            cbMtp.SelectedIndex = Math.Max(0, Math.Min(3, s.Mtp));
            cbKv.SelectedIndex = s.Kv == "q8_0" ? 1 : 0;
            nuDraft.Value = Clamp(nuDraft, s.DraftVocab);
            nuMargin.Value = Clamp(nuMargin, s.VramMargin);
            ckReason.Checked = s.Reasoning; ckPreserve.Checked = s.ReasoningPreserve;
            perVision[0] = Math.Max(0, Array.IndexOf(VisionModes, Settings.VisMode(s.Vision)));
            perVision[1] = Math.Max(0, Array.IndexOf(VisionModes, Settings.VisMode(s.LlamaVision)));
            perVision[2] = Math.Max(0, Array.IndexOf(VisionModes, Settings.VisMode(s.KraterVision)));
            tbTemp.Text = s.Temp; tbTopP.Text = s.TopP; tbTopK.Text = s.TopK; tbMinP.Text = s.MinP; tbPres.Text = s.Presence;
            ckAutoload.Checked = s.AutoStartServer; ckWinStart.Checked = winStart; ckMini.Checked = s.ShowMini;
            nuOpacity.Value = Clamp(nuOpacity, s.MiniOpacity);
            int ti = Array.IndexOf(Themes, s.Theme);
            cbTheme.SelectedIndex = ti < 0 ? 0 : ti;
            int li = Array.IndexOf(Languages, s.Language);
            cbLang.SelectedIndex = li < 0 ? 0 : li;
            tbOllama.Text = s.OllamaModel;
            int bi = s.BackendIndex;
            cbBackend.SelectedIndex = bi;               // calls ShowBackend through the event, but not in the constructor
            if (shownBackend != bi) ShowBackend(bi);    // (handler not attached yet) or if the index did not change
        }

        Settings Collect(out string err)
        {
            err = null;
            var s = ctx.Cfg.Clone();
            int b = Math.Max(0, cbBackend.SelectedIndex);
            s.Backend = Settings.Backends[b];
            var v4 = new string[3][]; // program, model, model ID, extra arguments of every backend
            for (int i = 0; i < 3; i++)
            {
                var t = i == b ? new[] { tbExe.Text, tbModel.Text, tbAlias.Text, tbExtra.Text } : perBackend[i];
                v4[i] = new[] { t[0].Trim().Trim('"'), t[1].Trim().Trim('"'), t[2].Trim(), t[3].Trim() };
            }
            s.ServerExe = v4[0][0]; s.Model = v4[0][1]; s.Alias = v4[0][2]; s.ExtraArgs = v4[0][3];
            s.LlamaExe = v4[1][0]; s.LlamaModel = v4[1][1]; s.LlamaAlias = v4[1][2]; s.LlamaArgs = v4[1][3];
            s.KraterExe = v4[2][0]; s.KraterModel = v4[2][1]; s.KraterAlias = v4[2][2]; s.KraterArgs = v4[2][3];
            s.Gpu = cbGpu.SelectedIndex >= 0 && cbGpu.SelectedIndex < gpuValues.Count ? gpuValues[cbGpu.SelectedIndex] : "auto";
            s.Host = tbHost.Text.Trim();
            s.Port = (int)nuPort.Value;
            int c;
            string ctxText = cbCtx.Text.Replace(".", "").Replace(",", "").Replace(" ", "").Trim();
            if (!int.TryParse(ctxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out c) || c < 4096 || c > s.MaxCtx)
                err = L.T("Kontextlänge: ganze Zahl zwischen 4096 und " + s.MaxCtx + ".", "Context length: integer between 4096 and " + s.MaxCtx + ".");
            else s.Ctx = c;
            s.Mtp = Math.Max(0, cbMtp.SelectedIndex);
            s.Kv = cbKv.SelectedIndex == 1 ? "q8_0" : "q4_0";
            s.DraftVocab = (int)nuDraft.Value;
            s.VramMargin = (int)nuMargin.Value;
            s.Reasoning = ckReason.Checked;
            s.ReasoningPreserve = ckPreserve.Checked;
            perVision[b] = VisionSelected;
            s.Vision = VisionModes[perVision[0]];
            s.LlamaVision = VisionModes[perVision[1]];
            s.KraterVision = VisionModes[perVision[2]];
            string v, num = L.T(": Zahl ≥ 0 oder leer.", ": number ≥ 0 or empty."), intg = L.T(": ganze Zahl ≥ 0 oder leer.", ": integer ≥ 0 or empty.");
            if (Settings.TryNum(tbTemp.Text, false, out v)) s.Temp = v; else err = err ?? L.T("Temperatur", "Temperature") + num;
            if (Settings.TryNum(tbTopP.Text, false, out v)) s.TopP = v; else err = err ?? "top_p" + num;
            if (Settings.TryNum(tbTopK.Text, true, out v)) s.TopK = v; else err = err ?? "top_k" + intg;
            if (Settings.TryNum(tbMinP.Text, false, out v)) s.MinP = v; else err = err ?? "min_p" + num;
            if (Settings.TryNum(tbPres.Text, false, out v)) s.Presence = v; else err = err ?? "presence_penalty" + num;
            s.AutoStartServer = ckAutoload.Checked;
            s.ShowMini = ckMini.Checked;
            s.MiniOpacity = (int)nuOpacity.Value;
            s.Theme = Themes[Math.Max(0, cbTheme.SelectedIndex)];
            s.Language = Languages[Math.Max(0, cbLang.SelectedIndex)];
            s.OllamaModel = tbOllama.Text.Trim();
            if (s.Host.Length == 0) err = err ?? L.T("Adresse (Host) darf nicht leer sein.", "Address (host) must not be empty.");
            if (s.RunAlias.Length == 0 || s.RunAlias.IndexOf('"') >= 0)
                err = err ?? L.T("Modell-ID darf nicht leer sein und keine Anführungszeichen enthalten.", "Model ID must not be empty or contain quotes.");
            if (s.RunExe.Length == 0) err = err ?? L.T("Server-Programm fehlt.", "Server program missing.");
            if (s.RunModel.Length == 0) err = err ?? L.T("Modell fehlt.", "Model missing.");
            return s;
        }

        void UpdatePreview()
        {
            if (tbPreview == null || switching || shownBackend < 0) return;
            string err;
            var s = Collect(out err);
            var dev = GpuProbe.Pick(gpuDevs, s.Gpu, s.Llama);
            string hip = dev != null ? dev.Index.ToString(CultureInfo.InvariantCulture) : Settings.IsAutoGpu(s.Gpu) ? null : s.Gpu;
            tbPreview.Text = (hip != null ? "HIP_VISIBLE_DEVICES=" + hip + "  " : "") + Settings.Quote(s.RunExe) + " " + s.BuildArgs();
            string merr; int mcount;
            string mf = ModelPath.Resolve(s.RunModel, out merr, out mcount, s.ModelExt);
            lbModelHint.ForeColor = mf == null ? Pal.Cur.Crit : Pal.Cur.Ink2;
            lbModelHint.Text = mf == null ? "✗ " + merr
                : "→ " + (mf.StartsWith(s.RunModel.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ? mf.Substring(s.RunModel.TrimEnd('\\').Length + 1) : Path.GetFileName(mf)) +
                  (mcount > 1 ? L.T("  (" + mcount + " Modelle gefunden, das erste wird verwendet – Unterordner wählen)",
                                    "  (" + mcount + " models found, the first is used – choose a subfolder)") : "");
            lbErr.Text = err ?? "";
        }

        void SaveAndClose()
        {
            string err;
            var s = Collect(out err);
            string title = L.T("Einstellungen", "Settings");
            if (err != null)
            {
                lbErr.Text = err;
                MessageBox.Show(this, err, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!File.Exists(s.RunExe) &&
                MessageBox.Show(this, L.T("Das Server-Programm wurde nicht gefunden:\n", "Server program not found:\n") + s.RunExe +
                                L.T("\n\nTrotzdem speichern?", "\n\nSave anyway?"), title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            if (ModelPath.Resolve(s.RunModel, s.ModelExt) == null &&
                MessageBox.Show(this, L.T("Kein Modell (*." + s.ModelExt + ") gefunden in:\n", "No model (*." + s.ModelExt + ") found in:\n") + s.RunModel +
                                L.T("\n\nTrotzdem speichern?", "\n\nSave anyway?"), title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            bool win = ckWinStart.Checked;
            Close();
            ctx.ApplySettings(s, win);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Child processes of a server (Krater: basalt.exe -> python -> python -> engine process)
    // ---------------------------------------------------------------------------------------------------------------
    static class ProcTree
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        // Children, grandchildren, ... of a running process, parents first. Windows reuses process IDs: a process older
        // than its supposed parent is not its child.
        public static List<int> Descendants(int root)
        {
            var res = new List<int>();
            if (root <= 0) return res;
            var parent = new List<KeyValuePair<int, int>>(); // child, parent
            IntPtr snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
            if (snap == new IntPtr(-1)) return res;
            try
            {
                var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                    parent.Add(new KeyValuePair<int, int>((int)e.th32ProcessID, (int)e.th32ParentProcessID));
            }
            finally { CloseHandle(snap); }
            var todo = new Queue<int>();
            todo.Enqueue(root);
            while (todo.Count > 0)
            {
                int p = todo.Dequeue();
                DateTime born = StartOf(p);
                foreach (var kv in parent)
                    if (kv.Value == p && kv.Key != p && kv.Key != root && !res.Contains(kv.Key) && StartOf(kv.Key) >= born) { res.Add(kv.Key); todo.Enqueue(kv.Key); }
            }
            return res;
        }

        static DateTime StartOf(int pid) { try { using (var p = Process.GetProcessById(pid)) return p.StartTime; } catch { return DateTime.MinValue; } }

        // The process called name with the largest working set, 0 = none.
        public static int Largest(List<int> pids, string name)
        {
            int best = 0; long ws = -1;
            foreach (int id in pids)
                try
                {
                    using (var p = Process.GetProcessById(id))
                        if (p.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase) && p.WorkingSet64 > ws) { ws = p.WorkingSet64; best = id; }
                }
                catch { }
            return best;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Win32: opt the server out of power throttling (EcoQoS), see bench\no_throttle.ps1; job object; window dragging
    // ---------------------------------------------------------------------------------------------------------------
    static class Native
    {
        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetProcessInformation(IntPtr hProcess, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);

        // Job object with KILL_ON_JOB_CLOSE: if the tray app exits or crashes, Windows kills the server too
        // (otherwise an orphaned server would keep ~20 GB of VRAM).
        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION Basic;
            public IO_COUNTERS Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        static IntPtr job = IntPtr.Zero;

        public static bool KillWithTray(Process p)
        {
            try
            {
                if (job == IntPtr.Zero)
                {
                    job = CreateJobObject(IntPtr.Zero, null);
                    var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    if (!SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ref info,
                                                 (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))))
                        return false;
                }
                return AssignProcessToJobObject(job, p.Handle);
            }
            catch { return false; }
        }

        public static bool DisablePowerThrottling(Process p)
        {
            try
            {
                // ProcessPowerThrottling = 4; control EXECUTION_SPEED (1) + IGNORE_TIMER_RESOLUTION (4), state 0 = never throttle
                var s = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = 5, StateMask = 0 };
                return SetProcessInformation(p.Handle, 4, ref s, (uint)Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE)));
            }
            catch { return false; }
        }
    }
}
