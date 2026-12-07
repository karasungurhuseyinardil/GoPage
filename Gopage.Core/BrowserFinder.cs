using Microsoft.Win32;

namespace Gopage.Core;

public enum BrowserKind { Chrome, Edge, Brave }

public sealed class BrowserFinder
{
    public string Find(BrowserKind browser, string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            if (File.Exists(overridePath)) return Path.GetFullPath(overridePath);
            throw new FileNotFoundException("The configured browser executable does not exist.", overridePath);
        }
        foreach (var path in CandidatePaths(browser))
            if (File.Exists(path)) return path;
        var names = browser switch { BrowserKind.Chrome => new[] { "google-chrome", "google-chrome-stable", "chromium", "chrome" }, BrowserKind.Edge => new[] { "microsoft-edge", "microsoft-edge-stable", "msedge" }, _ => new[] { "brave-browser", "brave" } };
        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in names)
                foreach (var suffix in OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", "" } : new[] { "" })
                { var candidate = Path.Combine(dir, name + suffix); if (File.Exists(candidate)) return candidate; }
        throw new FileNotFoundException($"Could not locate {browser}. Set GOPAGE_BROWSER_PATH or pass an executable override.");
    }

    private static IEnumerable<string> CandidatePaths(BrowserKind b)
    {
        if (OperatingSystem.IsWindows())
        {
            var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
            var rel = b switch { BrowserKind.Chrome => new[] { @"Google\Chrome\Application\chrome.exe" }, BrowserKind.Edge => new[] { @"Microsoft\Edge\Application\msedge.exe" }, _ => new[] { @"BraveSoftware\Brave-Browser\Application\brave.exe" } };
            foreach (var root in roots) foreach (var p in rel) yield return Path.Combine(root, p);
            var app = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrEmpty(app) && b == BrowserKind.Edge) yield return Path.Combine(app, @"Microsoft\Edge\Application\msedge.exe");
        }
        else if (OperatingSystem.IsMacOS())
        {
            var app = b switch { BrowserKind.Chrome => "Google Chrome", BrowserKind.Edge => "Microsoft Edge", _ => "Brave Browser" };
            yield return $"/Applications/{app}.app/Contents/MacOS/{(b == BrowserKind.Chrome ? "Google Chrome" : b == BrowserKind.Edge ? "Microsoft Edge" : "Brave Browser")}";
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return Path.Combine(home, "Applications", $"{app}.app", "Contents", "MacOS", app);
        }
        else
        {
            var dirs = new[] { "/usr/bin", "/usr/local/bin", "/snap/bin", "/opt/google/chrome", "/opt/microsoft/msedge", "/usr/lib/brave" };
            var names = b switch { BrowserKind.Chrome => new[] { "google-chrome", "google-chrome-stable", "chrome" }, BrowserKind.Edge => new[] { "microsoft-edge", "microsoft-edge-stable", "msedge" }, _ => new[] { "brave-browser", "brave" } };
            foreach (var d in dirs) foreach (var n in names) yield return Path.Combine(d, n);
        }
    }
}
