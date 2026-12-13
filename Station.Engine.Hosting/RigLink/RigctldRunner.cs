// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SimpleHPSDR.Server;

/// <summary>One of Hamlib's rig models, as <c>rigctld -l</c> lists it.</summary>
public sealed record HamlibModel(int Id, string Mfg, string Model, string Status);

/// <summary>The Hamlib on this computer, for the Rig page (GET /api/rig/hamlib).</summary>
public sealed record HamlibInfo
{
    /// <summary>rigctld was found.</summary>
    public bool Found { get; init; }
    public string? Path { get; init; }
    /// <summary>"Hamlib 4.7.2 …", as rigctld says.</summary>
    public string? Version { get; init; }
    /// <summary>What to do when it was not found.</summary>
    public string? Message { get; init; }
    public IReadOnlyList<HamlibModel> Models { get; init; } = [];
}

/// <summary>
/// Runs rigctld for the "hamlib" rig link: started when the link starts, on a free port on this
/// computer only, and stopped when it stops. The Hamlib already installed is used (Homebrew,
/// the distribution's package, Hamlib's Windows installer); nothing of Hamlib's is shipped.
///
/// DTR is held low (<c>-C dtr_state=OFF</c>): on many rigs it can be a key line. RTS is left to
/// Hamlib, which knows each rig's handshake (the TS-590's is hardware, and setting RTS is refused).
/// An engine that died leaves its rigctld behind holding the serial port: the next one stops it
/// (its process number is kept in <c>rigctld.pid</c> beside the engine's database).
/// </summary>
public sealed class RigctldRunner
{
    public const int DummyModel = 1;
    private const int KeepLines = 40;

    private readonly int _model;
    private readonly string _port;
    private readonly int _baud;
    private readonly string _conf;
    private readonly string _pathSetting;
    private readonly ILogger _log;
    private readonly object _sync = new();
    private Process? _process;
    private readonly Queue<string> _lines = new();
    private int? _exitCode;

    /// <summary>Test seam: where rigctld is, instead of searching.</summary>
    internal static string? PathForTest;
    /// <summary>Test seam: where the process number is kept.</summary>
    internal static string? PidFileForTest;

    public RigctldRunner(RigLinkSettings settings, ILogger log)
    {
        _model = settings.HamlibModel;
        _port = settings.Port;
        _baud = settings.Baud;
        _conf = settings.HamlibConf;
        _pathSetting = settings.RigctldPath;
        _log = log;
    }

    public bool HasExited
    {
        get
        {
            lock (_sync)
            {
                try { return _process is null || _process.HasExited; }
                catch { return true; }
            }
        }
    }

    /// <summary>Start rigctld (if it isn't running) and return the port it listens on.</summary>
    public async Task<int> StartAsync(CancellationToken ct)
    {
        if (!HasExited) await StopAsync().ConfigureAwait(false);
        string exe = Find(_pathSetting) ?? throw new IOException(NotFoundMessage);
        StopStale();
        int port = FreePort();
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (string a in Arguments(_model, _port, _baud, _conf, port)) psi.ArgumentList.Add(a);
        lock (_sync)
        {
            _lines.Clear();
            _exitCode = null;
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => Heard(e.Data);
            p.ErrorDataReceived += (_, e) => Heard(e.Data);
            p.Exited += (_, _) =>
            {
                lock (_sync) { try { _exitCode = p.ExitCode; } catch { } }
            };
            if (!p.Start()) throw new IOException($"rigctld ({exe}) could not be started.");
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _process = p;
            WritePid(p.Id);
        }
        _log.LogInformation("rig.link rigctld started: {Exe} {Args}", exe, string.Join(' ', psi.ArgumentList));
        return port;
    }

    /// <summary>rigctld's command line. DTR low on a serial port; the extra options the operator gave after it.</summary>
    internal static List<string> Arguments(int model, string rigPort, int baud, string conf, int listenPort)
    {
        var args = new List<string> { "-m", model.ToString(CultureInfo.InvariantCulture) };
        var confs = new List<string>();
        if (conf.Length > 0) confs.Add(conf);
        if (model != DummyModel && rigPort.Length > 0)
        {
            args.AddRange(["-r", rigPort, "-s", baud.ToString(CultureInfo.InvariantCulture)]);
            confs.Add("dtr_state=OFF");     // last: rigctld applies them in order, so nothing before it can undo it
        }
        if (confs.Count > 0) args.AddRange(["-C", string.Join(',', confs)]);
        args.AddRange(["-T", "127.0.0.1", "-t", listenPort.ToString(CultureInfo.InvariantCulture)]);
        return args;
    }

    private void Heard(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_sync)
        {
            _lines.Enqueue(line.Trim());
            while (_lines.Count > KeepLines) _lines.Dequeue();
        }
        if (_log.IsEnabled(LogLevel.Debug)) _log.LogDebug("rig.link rigctld: {Line}", line.Trim());
    }

    /// <summary>The last thing rigctld said that means something ("/dev/cu.x No such file or directory").</summary>
    public string LastWords()
    {
        lock (_sync)
        {
            return _lines.Reverse().FirstOrDefault(l =>
                !l.StartsWith("Terminating", StringComparison.Ordinal)
                && !l.Contains(" called", StringComparison.Ordinal)
                && !l.Contains("returning", StringComparison.Ordinal)) ?? "";
        }
    }

    public string WhyStopped()
    {
        string words = LastWords();
        int? code;
        lock (_sync) code = _exitCode;
        return $"rigctld stopped{(code is { } c ? $" (exit {c})" : "")}{(words.Length > 0 ? ": " + words : ".")}";
    }

    public Task StopAsync()
    {
        Process? p;
        lock (_sync)
        {
            p = _process;
            _process = null;
        }
        if (p is null) return Task.CompletedTask;
        return Task.Run(() =>
        {
            try
            {
                if (!p.HasExited)
                {
                    // Its standard input closed first: a gentle way out, then the hard one.
                    try { p.StandardInput.Close(); } catch { }
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(2000);
                }
            }
            catch (Exception ex) { _log.LogDebug(ex, "rig.link stopping rigctld threw"); }
            finally
            {
                int pid = 0;
                try { pid = p.Id; } catch { }
                try { p.Dispose(); } catch { }
                DeletePid(pid);
                _log.LogInformation("rig.link rigctld stopped");
            }
        });
    }

    // ---- an earlier engine's rigctld -----------------------------------------------------------

    private static string PidFile => PidFileForTest
        ?? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(PrefsDbPath.EngineGet()) ?? ".", "rigctld.pid");

    private static void WritePid(int pid)
    {
        try { File.WriteAllText(PidFile, pid.ToString(CultureInfo.InvariantCulture)); } catch { }
    }

    // Only this rigctld's number: a runner stopping late must not remove the next one's.
    private static void DeletePid(int? pid = null)
    {
        try
        {
            if (pid is { } mine && (!File.Exists(PidFile) || File.ReadAllText(PidFile).Trim() != mine.ToString(CultureInfo.InvariantCulture)))
                return;
            File.Delete(PidFile);
        }
        catch { }
    }

    /// <summary>A path the operator may give for rigctld: a file called rigctld (or rigctld.exe), nothing else.</summary>
    public static bool IsRigctldPath(string path) =>
        System.IO.Path.GetFileName(path.Trim()) is "rigctld" or "rigctld.exe" && File.Exists(path.Trim());

    private void StopStale()
    {
        try
        {
            if (!File.Exists(PidFile)) return;
            if (!int.TryParse(File.ReadAllText(PidFile).Trim(), out int pid)) { DeletePid(); return; }
            lock (_sync) if (_process is { } mine && mine.Id == pid) return;
            using var stale = Process.GetProcessById(pid);
            if (stale.ProcessName.StartsWith("rigctld", StringComparison.OrdinalIgnoreCase))
            {
                _log.LogWarning("rig.link stopping a rigctld left running by an earlier engine (pid {Pid})", pid);
                stale.Kill(entireProcessTree: true);
                stale.WaitForExit(2000);
            }
        }
        catch (ArgumentException) { /* no such process */ }
        catch (Exception ex) { _log.LogDebug(ex, "rig.link checking for an old rigctld threw"); }
        DeletePid();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // ---- finding Hamlib ------------------------------------------------------------------------

    public static string NotFoundMessage =>
        "rigctld was not found. Install Hamlib "
        + (OperatingSystem.IsMacOS() ? "(Homebrew: brew install hamlib)"
            : OperatingSystem.IsWindows() ? "(Hamlib's Windows installer, from hamlib.github.io)"
            : "(Debian, Ubuntu, Raspberry Pi OS: sudo apt install libhamlib-utils)")
        + ", or give rigctld's path on the Rig page.";

    /// <summary>Where rigctld is: the path the operator gave, else the usual places. Null when it isn't.</summary>
    public static string? Find(string? setting)
    {
        if (PathForTest is { } test) return test;
        if (!string.IsNullOrWhiteSpace(setting))
            return IsRigctldPath(setting) ? setting.Trim() : null;
        string exe = OperatingSystem.IsWindows() ? "rigctld.exe" : "rigctld";
        var dirs = new List<string>();
        // The engine started from the app bundle has launchd's short PATH: Homebrew's folders are added.
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        if (OperatingSystem.IsWindows())
        {
            foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                try
                {
                    // hamlib-w64-4.6.2\bin and the like, newest first.
                    foreach (string d in Directory.GetDirectories(root, "hamlib*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                        dirs.Add(System.IO.Path.Combine(d, "bin"));
                }
                catch { }
            }
        }
        else
        {
            dirs.AddRange(["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/opt/local/bin", "/snap/bin"]);
        }
        foreach (string d in dirs)
        {
            try
            {
                string p = System.IO.Path.Combine(d.Trim(), exe);
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    private static readonly SemaphoreSlim InfoLock = new(1, 1);
    private static (string? Setting, HamlibInfo Info)? _info;

    /// <summary>rigctld's version and its list of rig models (cached; <paramref name="refresh"/> runs it again).</summary>
    public static async Task<HamlibInfo> InfoAsync(string? setting, bool refresh, CancellationToken ct)
    {
        await InfoLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && _info is { } cached && cached.Setting == setting) return cached.Info;
            var info = await ReadInfoAsync(setting, ct).ConfigureAwait(false);
            _info = (setting, info);
            return info;
        }
        finally { InfoLock.Release(); }
    }

    private static async Task<HamlibInfo> ReadInfoAsync(string? setting, CancellationToken ct)
    {
        if (Find(setting) is not { } exe)
            return new HamlibInfo { Found = false, Message = NotFoundMessage };
        try
        {
            string version = (await RunAsync(exe, ["--version"], ct).ConfigureAwait(false)).Trim();
            version = version.StartsWith("rigctld", StringComparison.OrdinalIgnoreCase) ? version[7..].Trim() : version;
            var models = ParseList(await RunAsync(exe, ["-l"], ct).ConfigureAwait(false));
            return new HamlibInfo { Found = true, Path = exe, Version = version.Split('\n')[0].Trim(), Models = models };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HamlibInfo { Found = false, Path = exe, Message = $"{exe} could not be run: {ex.Message}" };
        }
    }

    private static async Task<string> RunAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("it did not start");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(10_000);
        var output = p.StandardOutput.ReadToEndAsync(timeout.Token);
        _ = p.StandardError.ReadToEndAsync(timeout.Token);
        try { await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw;
        }
        return await output.ConfigureAwait(false);
    }

    /// <summary><c>rigctld -l</c>'s table: columns found from the header, as their widths have changed between versions.</summary>
    internal static List<HamlibModel> ParseList(string text)
    {
        var models = new List<HamlibModel>();
        string[] lines = text.Replace("\r", "").Split('\n');
        int mfg = -1, model = -1, version = -1, status = -1;
        foreach (string line in lines)
        {
            if (mfg < 0)
            {
                if (line.Contains("Mfg") && line.Contains("Model"))
                {
                    mfg = line.IndexOf("Mfg", StringComparison.Ordinal);
                    model = line.IndexOf("Model", mfg, StringComparison.Ordinal);
                    version = line.IndexOf("Version", model, StringComparison.Ordinal);
                    status = line.IndexOf("Status", Math.Max(version, model), StringComparison.Ordinal);
                }
                continue;
            }
            if (line.Length <= model || !int.TryParse(line[..mfg].Trim(), out int id)) continue;
            string Col(int from, int to) =>
                from < 0 || from >= line.Length ? "" : line[from..(to < 0 || to > line.Length ? line.Length : to)].Trim();
            string st = Col(status, -1).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            models.Add(new HamlibModel(id, Col(mfg, model), Col(model, version), st));
        }
        return models;
    }
}
