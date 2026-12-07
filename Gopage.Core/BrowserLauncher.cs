using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace Gopage.Core;

public sealed record LaunchOptions(BrowserKind Browser = BrowserKind.Chrome, bool Headless = false, string? Profile = null, string? ExecutablePath = null, string? InitialUrl = null);

public sealed class BrowserSession : IAsyncDisposable
{
    private readonly Process process;
    private readonly bool temporary;
    private readonly IntPtr job;
    public bool ProcessExited { get; private set; }
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string UserDataDirectory { get; }
    public Uri DebuggerAddress { get; }
    public Uri BrowserWebSocket { get; }
    public Process Process => process;
    internal BrowserSession(Process process, string dir, bool temporary, Uri address, Uri browserWebSocket, IntPtr job) { this.process=process; UserDataDirectory=dir; this.temporary=temporary; DebuggerAddress=address; BrowserWebSocket=browserWebSocket; this.job=job; }
    public Task WaitForExitAsync(CancellationToken ct=default)=>process.WaitForExitAsync(ct);
    public async ValueTask DisposeAsync()
    {
        if(!OperatingSystem.IsWindows())BrowserJob.TerminateGroup(process.Id);
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); ProcessExited=process.HasExited; } catch { }
        if(job!=IntPtr.Zero)BrowserJob.Close(job);
        process.Dispose();
        if (temporary) { try { Directory.Delete(UserDataDirectory, true); } catch { } }
    }
}

public sealed class BrowserLauncher(BrowserFinder? finder = null)
{
    private readonly BrowserFinder finder = finder ?? new();
    public async Task<BrowserSession> LaunchAsync(LaunchOptions options, CancellationToken cancellationToken = default)
    {
        var envPath = Environment.GetEnvironmentVariable("GOPAGE_BROWSER_PATH");
        var executable = finder.Find(options.Browser, options.ExecutablePath ?? envPath);
        var temporary = string.IsNullOrWhiteSpace(options.Profile);
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!OperatingSystem.IsWindows()) root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var baseDir = Path.Combine(root, ".gopage", "profiles");
        Directory.CreateDirectory(baseDir);
        var dataDir = temporary ? Path.Combine(Path.GetTempPath(), "gopage-" + Guid.NewGuid().ToString("N")) : Path.Combine(baseDir, SafeName(options.Profile!));
        Directory.CreateDirectory(dataDir);
        var setsid=new[]{"/usr/bin/setsid","/bin/setsid"}.FirstOrDefault(p=>OperatingSystem.IsLinux()&&File.Exists(p));
        var start = new ProcessStartInfo(setsid??executable) { UseShellExecute=false, RedirectStandardError=true, RedirectStandardOutput=false, CreateNoWindow=options.Headless };
        void Arg(string value) => start.ArgumentList.Add(value);
        if(setsid is not null)Arg(executable);
        Arg("--remote-debugging-port=0"); Arg("--remote-allow-origins=*"); Arg($"--user-data-dir={dataDir}"); Arg("--no-first-run"); Arg("--no-default-browser-check");
        if (options.Headless) { Arg("--headless=new"); Arg("--disable-gpu"); }
        if (OperatingSystem.IsLinux() && Environment.UserName == "root") Arg("--no-sandbox");
        Arg(options.InitialUrl ?? "about:blank");
        var proc = new Process { StartInfo=start, EnableRaisingEvents=true };
        var job = IntPtr.Zero;
        try
        {
            if (!proc.Start()) throw new InvalidOperationException("Browser process did not start.");
            job = OperatingSystem.IsWindows() ? BrowserJob.Assign(proc) : IntPtr.Zero;
            var addressTask = ReadDebuggerAddressAsync(proc, cancellationToken);
            var ws = await addressTask.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            var addr = new UriBuilder("http", ws.Host, ws.Port).Uri;
            return new BrowserSession(proc, dataDir, temporary, addr, ws, job);
        }
        catch { try { if (!proc.HasExited) proc.Kill(true); } catch {} if(job!=IntPtr.Zero)BrowserJob.Close(job); proc.Dispose(); if(temporary) try{Directory.Delete(dataDir,true);}catch{} throw; }
    }
    private static async Task<Uri> ReadDebuggerAddressAsync(Process process, CancellationToken ct)
    {
        var pattern = new Regex(@"DevTools listening on (ws://[^\s]+)", RegexOptions.Compiled);
        while (!process.HasExited)
        {
            var line = await process.StandardError.ReadLineAsync(ct);
            if (line is null) break;
            var match = pattern.Match(line);
            if (match.Success && Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out var ws))
                return ws;
        }
        throw new InvalidOperationException("Browser exited before announcing its DevTools endpoint. Ensure Chromium writes DevTools output to stderr.");
    }
    private static string SafeName(string name)
    {
        var safe = Regex.Replace(name.Trim(), @"[^A-Za-z0-9_.-]", "_");
        if (safe.Length == 0 || safe is "." or "..") throw new ArgumentException("Profile name is invalid.", nameof(name));
        return safe;
    }
}

internal static class BrowserJob
{
    private const uint JobObjectExtendedLimitInformation=9;
    private const uint KillOnJobClose=0x2000;
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimit { public long PerProcessUserTimeLimit,PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize,MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass,SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOperationCount,WriteOperationCount,OtherOperationCount,ReadTransferCount,WriteTransferCount,OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimit { public BasicLimit BasicLimitInformation; public IoCounters IoInfo; public UIntPtr ProcessMemoryLimit,JobMemoryLimit,PeakProcessMemoryUsed,PeakJobMemoryUsed; }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern IntPtr CreateJobObject(IntPtr attributes,string? name);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(IntPtr job,uint infoClass,ref ExtendedLimit info,uint length);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("libc",SetLastError=true)] private static extern int kill(int pid,int signal);
    public static IntPtr Assign(Process process)
    {
        var handle=CreateJobObject(IntPtr.Zero,null);if(handle==IntPtr.Zero)return IntPtr.Zero;
        var info=new ExtendedLimit();info.BasicLimitInformation.LimitFlags=KillOnJobClose;
        if(!SetInformationJobObject(handle,JobObjectExtendedLimitInformation,ref info,(uint)Marshal.SizeOf<ExtendedLimit>())||!AssignProcessToJobObject(handle,process.Handle)){CloseHandle(handle);return IntPtr.Zero;}
        return handle;
    }
    public static void Close(IntPtr handle)=>CloseHandle(handle);
    public static void TerminateGroup(int processId){try{kill(-processId,15);}catch{}}
}
