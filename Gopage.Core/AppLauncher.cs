using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gopage.Core;

/// <summary>An app Gopage may open. <paramref name="Target"/> is a file for registered apps, else a Start menu app ID.</summary>
public sealed record DesktopApp(string Name,string Target,bool Registered);

/// <summary>
/// Opens apps by name: those in the Windows Start menu and those the user registered with <c>gopage app add</c>. Callers
/// can never pass a path, a command line or arguments, so an agent misled by a web page cannot run arbitrary commands.
/// </summary>
public static partial class AppLauncher
{
    public static string DefaultRegistry=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".gopage","apps.json");

    public static void Add(string name,string path,string? registry=null)
    {
        name=name.Trim();
        if(name.Length==0)throw new ArgumentException("Give the app a name.");
        path=Path.GetFullPath(path);
        if(!File.Exists(path))throw new FileNotFoundException($"There is no file '{path}'.");
        if(Path.GetExtension(path).ToLowerInvariant() is not(".exe" or ".lnk"))throw new ArgumentException("Only .exe and .lnk files can be registered.");
        var apps=ReadRegistry(registry);apps[name]=path;WriteRegistry(apps,registry);
    }

    public static bool Remove(string name,string? registry=null)
    {
        var apps=ReadRegistry(registry);
        if(!apps.Remove(name.Trim()))return false;
        WriteRegistry(apps,registry);return true;
    }

    /// <summary>Registered apps first, then the Start menu; a registered name hides a Start menu entry with the same name.</summary>
    public static async Task<IReadOnlyList<DesktopApp>> ListAsync(string? filter=null,string? registry=null,CancellationToken ct=default)
    {
        var apps=ReadRegistry(registry).Select(a=>new DesktopApp(a.Key,a.Value,true)).ToList();
        apps.AddRange((await StartMenuAsync(ct)).Where(s=>!apps.Any(a=>WhatsAppExports.Fold(a.Name)==WhatsAppExports.Fold(s.Name))));
        var wanted=WhatsAppExports.Fold(filter??"").Trim();
        return apps.Where(a=>WhatsAppExports.Fold(a.Name).Contains(wanted,StringComparison.Ordinal)).OrderByDescending(a=>a.Registered).ThenBy(a=>a.Name,StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static async Task<string> OpenAsync(string name,string? registry=null,CancellationToken ct=default)
    {
        RequireWindows();
        // A registered name needs no Start menu lookup, which takes about a second.
        var app=ReadRegistry(registry).Where(a=>WhatsAppExports.Fold(a.Key)==WhatsAppExports.Fold(name).Trim()).Select(a=>new DesktopApp(a.Key,a.Value,true)).FirstOrDefault()
            ??Find(await ListAsync(null,registry,ct),name);
        if(app.Registered)StartFile(app.Target,[]);
        else using(Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe")){ArgumentList={"shell:AppsFolder\\"+app.Target}})){}
        return $"Asked Windows to open {app.Name}.";
    }

    /// <summary>
    /// Asks AnyDesk to connect to <paramref name="address"/>. The other side still has to accept the request (or AnyDesk
    /// asks the user for the password): Gopage takes no password.
    /// </summary>
    public static string ConnectAnyDesk(string address,string? registry=null)
    {
        var target=NormalizeAnyDeskAddress(address);
        RequireWindows();
        var exe=ReadRegistry(registry).Where(a=>WhatsAppExports.Fold(a.Key)=="anydesk").Select(a=>a.Value).FirstOrDefault()
            ??new[]{Environment.SpecialFolder.ProgramFilesX86,Environment.SpecialFolder.ProgramFiles}.Select(f=>Path.Combine(Environment.GetFolderPath(f),"AnyDesk","AnyDesk.exe")).FirstOrDefault(File.Exists)
            ??throw new FileNotFoundException("AnyDesk is not installed. For the portable version the user can run: gopage app add anydesk <path to AnyDesk.exe>");
        StartFile(exe,[target]);
        return $"Asked AnyDesk to connect to {target}. The other side must accept, or AnyDesk asks the user for the password.";
    }

    /// <summary>Accepts an ID such as "123 456 789" or an alias such as name@ad; anything else could be read as an option.</summary>
    internal static string NormalizeAnyDeskAddress(string address)
    {
        var value=address.Trim();
        var digits=value.Replace(" ","").Replace("\u00a0","");
        if(IdPattern().IsMatch(digits))return digits;
        if(AliasPattern().IsMatch(value))return value;
        throw new ArgumentException("Give an AnyDesk ID (9 or 10 digits) or an alias such as name@ad.");
    }

    internal static DesktopApp Find(IReadOnlyList<DesktopApp> apps,string name)
    {
        var wanted=WhatsAppExports.Fold(name).Trim();
        if(wanted.Length==0)throw new ArgumentException("Give the app name.");
        var exact=apps.Where(a=>WhatsAppExports.Fold(a.Name)==wanted).ToList();
        if(exact.Count>0)return exact[0];
        var found=apps.Where(a=>WhatsAppExports.Fold(a.Name).Contains(wanted,StringComparison.Ordinal)).ToList();
        return found.Count switch
        {
            1=>found[0],
            0=>throw new KeyNotFoundException($"No app named '{name}' in the Start menu or among the registered apps. The user can register one: gopage app add <name> <path to .exe>"),
            _=>throw new ArgumentException($"'{name}' matches several apps: {string.Join(", ",found.Take(10).Select(a=>$"'{a.Name}'"))}. Give the full name.")
        };
    }

    /// <summary>Drops links to web pages and uninstallers from the Start menu entries.</summary>
    internal static List<DesktopApp> ParseStartMenu(string json)
    {
        using var doc=JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(e=>new DesktopApp(e.GetProperty("Name").GetString()??"",e.GetProperty("AppID").GetString()??"",false))
            .Where(a=>a.Name.Length>0&&a.Target.Length>0&&!a.Target.Contains("://",StringComparison.Ordinal)&&!Uninstaller().IsMatch(WhatsAppExports.Fold(a.Name))).ToList();
    }

    private static async Task<List<DesktopApp>> StartMenuAsync(CancellationToken ct)
    {
        RequireWindows();
        var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe"))
        {
            ArgumentList={"-NoProfile","-NonInteractive","-Command","[Console]::OutputEncoding=[Text.Encoding]::UTF8; ConvertTo-Json -Compress @(Get-StartApps | Select-Object Name,AppID)"},
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,UseShellExecute=false,CreateNoWindow=true
        };
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var ps=Process.Start(start)!;ps.StandardInput.Close();
        try
        {
            var error=ps.StandardError.ReadToEndAsync(limit.Token);
            var json=(await ps.StandardOutput.ReadToEndAsync(limit.Token)).TrimStart('\ufeff').Trim();
            await ps.WaitForExitAsync(limit.Token);
            if(!json.StartsWith('['))throw new InvalidOperationException("Could not read the Start menu apps: "+(await error).Trim());
            return ParseStartMenu(json);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){try{ps.Kill(true);}catch(InvalidOperationException){}throw new TimeoutException("Reading the Start menu apps took longer than 20 s.");}
    }

    private static void StartFile(string file,string[] arguments)
    {
        if(!File.Exists(file))throw new FileNotFoundException($"'{file}' no longer exists. Register the app again with gopage app add.");
        // Through the shell, so an app that needs it can show its elevation prompt.
        var start=new ProcessStartInfo(file){UseShellExecute=true,WorkingDirectory=Path.GetDirectoryName(file)!};
        foreach(var a in arguments)start.ArgumentList.Add(a);
        Process.Start(start)?.Dispose();
    }

    private static Dictionary<string,string> ReadRegistry(string? registry)
    {
        registry??=DefaultRegistry;
        var apps=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if(!File.Exists(registry))return apps;
        foreach(var (name,path) in JsonSerializer.Deserialize(File.ReadAllText(registry),AppRegistryJsonContext.Default.DictionaryStringString)??[])apps[name]=path;
        return apps;
    }

    private static void WriteRegistry(Dictionary<string,string> apps,string? registry)
    {
        registry??=DefaultRegistry;Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
        File.WriteAllText(registry,JsonSerializer.Serialize(apps,AppRegistryJsonContext.Default.DictionaryStringString));
    }

    private static void RequireWindows(){if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("Opening desktop apps works on Windows only.");}

    [GeneratedRegex(@"^[0-9]{9,10}\z")] private static partial Regex IdPattern();
    [GeneratedRegex(@"^[\p{L}\p{N}_][\p{L}\p{N}_.-]*@[A-Za-z0-9][A-Za-z0-9_-]*\z")] private static partial Regex AliasPattern();
    [GeneratedRegex(@"\buninstall|\bkaldir")] private static partial Regex Uninstaller();
}

[JsonSourceGenerationOptions(WriteIndented=true)]
[JsonSerializable(typeof(Dictionary<string,string>))]
internal sealed partial class AppRegistryJsonContext:JsonSerializerContext{}
