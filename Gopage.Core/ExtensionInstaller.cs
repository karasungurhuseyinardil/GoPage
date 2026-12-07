using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace Gopage.Core;

/// <summary>Browsers that can host the Gopage Bridge extension.</summary>
public enum BridgeBrowser{Chrome,Edge,Brave,Chromium}

public sealed record BridgeRegistration(BridgeBrowser Browser,string Location,bool Registered);
public sealed record BridgeInstallResult(string ExtensionDirectory,string HostManifestPath,string HostExecutable,string ExtensionId,IReadOnlyList<string> AllowedExtensionIds,IReadOnlyList<BridgeRegistration> Registrations);

/// <summary>
/// Installs the Gopage Bridge: writes the embedded extension to disk, copies this Gopage build to a versioned host
/// folder (so the original build output is never locked by a running host) and registers the native messaging host
/// for the current user only (HKCU on Windows, per-user manifest folders elsewhere).
/// </summary>
public static class ExtensionInstaller
{
    private static readonly string[] ExtensionFiles=["manifest.json","background.js","icons/icon16.png","icons/icon32.png","icons/icon48.png","icons/icon128.png"];

    public static string RootDirectory=>OperatingSystem.IsWindows()
        ?Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Gopage")
        :Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".gopage");
    public static string ExtensionDirectory=>Path.Combine(RootDirectory,"extension");
    public static string HostRootDirectory=>Path.Combine(RootDirectory,"host");
    public static string WindowsManifestPath=>Path.Combine(RootDirectory,"native-host",ExtensionBridge.HostName+".json");
    /// <summary>Extension IDs added with <c>--extension-id</c> (for example a store copy whose ID is not built in yet), one per line.</summary>
    public static string ExtraExtensionIdsPath=>Path.Combine(RootDirectory,"allowed-extension-ids.txt");

    public static BridgeInstallResult Install(IReadOnlyCollection<BridgeBrowser>? browsers=null,IEnumerable<string>? extraExtensionIds=null)
    {
        browsers??=Enum.GetValues<BridgeBrowser>();
        var extra=(extraExtensionIds??[]).Select(id=>id.Trim()).Where(id=>id.Length>0).ToList();
        foreach(var id in extra)if(!IsValidExtensionId(id))throw new ArgumentException($"'{id}' is not an extension ID (32 letters a-p, shown on the browser's extensions page).");
        if(extra.Count>0)
        {
            Directory.CreateDirectory(RootDirectory);
            File.WriteAllLines(ExtraExtensionIdsPath,ReadExtraExtensionIds().Concat(extra).Distinct(StringComparer.Ordinal));
        }
        var extensionDir=WriteExtension();
        var hostExe=CopyHost();
        var manifest=BuildHostManifest(hostExe);
        var registrations=new List<BridgeRegistration>();
        string manifestPath;
        if(OperatingSystem.IsWindows())
        {
            manifestPath=WindowsManifestPath;
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
            File.WriteAllText(manifestPath,manifest);
            foreach(var b in browsers)
            {
                using var key=Registry.CurrentUser.CreateSubKey(RegistryKeyPath(b));
                key.SetValue("",manifestPath);
                registrations.Add(new(b,@"HKCU\"+RegistryKeyPath(b),true));
            }
        }
        else
        {
            manifestPath="";
            foreach(var b in browsers)
            {
                var path=UnixManifestPath(b);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path,manifest);
                manifestPath=manifestPath.Length==0?path:manifestPath;
                registrations.Add(new(b,path,true));
            }
        }
        return new BridgeInstallResult(extensionDir,manifestPath,hostExe,ExtensionBridge.ExtensionId,ExtensionBridge.AllowedExtensionIds,registrations);
    }

    public static void Uninstall()
    {
        foreach(var b in Enum.GetValues<BridgeBrowser>())
        {
            if(OperatingSystem.IsWindows())Registry.CurrentUser.DeleteSubKeyTree(RegistryKeyPath(b),throwOnMissingSubKey:false);
            else TryDelete(UnixManifestPath(b));
        }
        if(OperatingSystem.IsWindows())TryDelete(WindowsManifestPath);
        TryDelete(ExtraExtensionIdsPath);
        TryDeleteDirectory(ExtensionDirectory);
        if(Directory.Exists(HostRootDirectory))foreach(var d in Directory.GetDirectories(HostRootDirectory))TryDeleteDirectory(d);
    }

    public static IReadOnlyList<BridgeRegistration> Status()
    {
        var list=new List<BridgeRegistration>();
        foreach(var b in Enum.GetValues<BridgeBrowser>())
        {
            if(OperatingSystem.IsWindows())
            {
                using var key=Registry.CurrentUser.OpenSubKey(RegistryKeyPath(b));
                var value=key?.GetValue("") as string;
                list.Add(new(b,value??@"HKCU\"+RegistryKeyPath(b),value is not null&&File.Exists(value)));
            }
            else{var path=UnixManifestPath(b);list.Add(new(b,path,File.Exists(path)));}
        }
        return list;
    }

    /// <summary>Writes the embedded extension files and returns the folder to load with "Load unpacked".</summary>
    public static string WriteExtension()
    {
        Directory.CreateDirectory(ExtensionDirectory);
        var assembly=typeof(ExtensionInstaller).Assembly;
        foreach(var name in ExtensionFiles)
        {
            using var resource=assembly.GetManifestResourceStream("Gopage.Extension."+name.Replace('/','.'))??throw new InvalidOperationException($"Embedded extension file '{name}' is missing.");
            var path=Path.Combine(ExtensionDirectory,name.Replace('/',Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file=File.Create(path);
            resource.CopyTo(file);
        }
        return ExtensionDirectory;
    }

    public static IReadOnlyList<string> ReadExtraExtensionIds()
    {
        try{return File.Exists(ExtraExtensionIdsPath)?[..File.ReadAllLines(ExtraExtensionIdsPath).Select(l=>l.Trim()).Where(IsValidExtensionId)]:[];}
        catch(IOException){return [];}
        catch(UnauthorizedAccessException){return [];}
    }

    public static bool IsValidExtensionId(string id)=>id.Length==32&&id.All(c=>c is >='a' and <='p');

    /// <summary>
    /// Writes the zip to upload to the Chrome Web Store or Edge Add-ons: the extension files with the manifest's
    /// <c>key</c> removed, because stores reject it and assign their own ID.
    /// </summary>
    public static string PackForStore(string zipPath)
    {
        zipPath=Path.GetFullPath(zipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        if(File.Exists(zipPath))File.Delete(zipPath);
        var assembly=typeof(ExtensionInstaller).Assembly;
        using var zip=ZipFile.Open(zipPath,ZipArchiveMode.Create);
        foreach(var name in ExtensionFiles)
        {
            using var resource=assembly.GetManifestResourceStream("Gopage.Extension."+name.Replace('/','.'))??throw new InvalidOperationException($"Embedded extension file '{name}' is missing.");
            using var entry=zip.CreateEntry(name,CompressionLevel.Optimal).Open();
            if(name=="manifest.json")
            {
                var manifest=JsonNode.Parse(resource)!.AsObject();
                manifest.Remove("key");
                using var w=new Utf8JsonWriter(entry,new JsonWriterOptions{Indented=true});
                manifest.WriteTo(w);
            }
            else resource.CopyTo(entry);
        }
        return zipPath;
    }

    /// <summary>Reads the embedded manifest's public key and derives the extension ID the browser will assign.</summary>
    public static string EmbeddedExtensionId()
    {
        using var resource=typeof(ExtensionInstaller).Assembly.GetManifestResourceStream("Gopage.Extension.manifest.json")!;
        using var doc=JsonDocument.Parse(resource);
        return ComputeExtensionId(doc.RootElement.GetProperty("key").GetString()!);
    }

    /// <summary>Chromium extension ID: first 128 bits of SHA-256 of the public key, hex digits mapped to a-p.</summary>
    public static string ComputeExtensionId(string base64PublicKey)
    {
        var hash=SHA256.HashData(Convert.FromBase64String(base64PublicKey));
        return string.Concat(Convert.ToHexStringLower(hash.AsSpan(0,16)).Select(c=>(char)('a'+Convert.ToInt32(c.ToString(),16))));
    }

    private static string CopyHost()
    {
        var process=Environment.ProcessPath??throw new InvalidOperationException("Cannot determine the Gopage executable path.");
        var exeName=Path.GetFileName(process);
        if(Path.GetFileNameWithoutExtension(exeName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run 'extension install' from the built Gopage executable (Gopage.Cli.exe), not through 'dotnet run'.");
        var source=Path.GetDirectoryName(process)!;
        Directory.CreateDirectory(HostRootDirectory);
        var target=Path.Combine(HostRootDirectory,DateTime.UtcNow.ToString("yyyyMMddHHmmssfff",System.Globalization.CultureInfo.InvariantCulture));
        if(!Path.GetFullPath(source).StartsWith(Path.GetFullPath(HostRootDirectory),StringComparison.OrdinalIgnoreCase))
        {
            CopyDirectory(source,target);
            foreach(var old in Directory.GetDirectories(HostRootDirectory))
                if(!string.Equals(old,target,StringComparison.OrdinalIgnoreCase))TryDeleteDirectory(old);
            var exe=Path.Combine(target,exeName);
            if(!OperatingSystem.IsWindows())File.SetUnixFileMode(exe,File.GetUnixFileMode(process));
            return exe;
        }
        return process;
    }

    private static void CopyDirectory(string source,string target)
    {
        Directory.CreateDirectory(target);
        foreach(var file in Directory.GetFiles(source))
            if(!file.EndsWith(".pdb",StringComparison.OrdinalIgnoreCase))File.Copy(file,Path.Combine(target,Path.GetFileName(file)),true);
        foreach(var dir in Directory.GetDirectories(source))CopyDirectory(dir,Path.Combine(target,Path.GetFileName(dir)));
    }

    private static string BuildHostManifest(string hostExe)
    {
        using var stream=new MemoryStream();
        using(var w=new Utf8JsonWriter(stream,new JsonWriterOptions{Indented=true}))
        {
            w.WriteStartObject();
            w.WriteString("name",ExtensionBridge.HostName);
            w.WriteString("description","Gopage Bridge native messaging host");
            w.WriteString("path",hostExe);
            w.WriteString("type","stdio");
            w.WriteStartArray("allowed_origins");foreach(var id in ExtensionBridge.AllowedExtensionIds)w.WriteStringValue($"chrome-extension://{id}/");w.WriteEndArray();
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string RegistryKeyPath(BridgeBrowser b)=>b switch
    {
        BridgeBrowser.Chrome=>@"Software\Google\Chrome\NativeMessagingHosts\"+ExtensionBridge.HostName,
        BridgeBrowser.Edge=>@"Software\Microsoft\Edge\NativeMessagingHosts\"+ExtensionBridge.HostName,
        BridgeBrowser.Brave=>@"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\"+ExtensionBridge.HostName,
        _=>@"Software\Chromium\NativeMessagingHosts\"+ExtensionBridge.HostName
    };

    private static string UnixManifestPath(BridgeBrowser b)
    {
        var home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dir=OperatingSystem.IsMacOS()
            ?Path.Combine(home,"Library","Application Support",b switch{BridgeBrowser.Chrome=>"Google/Chrome",BridgeBrowser.Edge=>"Microsoft Edge",BridgeBrowser.Brave=>"BraveSoftware/Brave-Browser",_=>"Chromium"})
            :Path.Combine(home,".config",b switch{BridgeBrowser.Chrome=>"google-chrome",BridgeBrowser.Edge=>"microsoft-edge",BridgeBrowser.Brave=>"BraveSoftware/Brave-Browser",_=>"chromium"});
        return Path.Combine(dir,"NativeMessagingHosts",ExtensionBridge.HostName+".json");
    }

    private static void TryDelete(string path){try{if(File.Exists(path))File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}}
    private static void TryDeleteDirectory(string path){try{if(Directory.Exists(path))Directory.Delete(path,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
}
