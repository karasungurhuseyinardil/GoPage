using System.Diagnostics;
using Microsoft.Win32;

namespace Gopage.Core;

/// <summary>
/// Opens the WhatsApp desktop app through its <c>whatsapp:</c> link. Only that scheme is ever started, and a message is
/// only prefilled: the user presses Send.
/// </summary>
public static class WhatsAppLauncher
{
    // Windows does not reliably pass longer links on to the app.
    internal const int MaxLinkLength=2000;

    /// <summary>Builds the link: the app itself, a chat with <paramref name="phone"/>, and/or a prefilled message.</summary>
    public static string BuildLink(string? phone=null,string? text=null)
    {
        var query=new List<string>();
        if(!string.IsNullOrWhiteSpace(phone))query.Add("phone="+NormalizePhone(phone));
        if(!string.IsNullOrWhiteSpace(text))query.Add("text="+Uri.EscapeDataString(text));
        if(query.Count==0)return "whatsapp://";
        var link="whatsapp://send?"+string.Join('&',query);
        if(link.Length>MaxLinkLength)throw new ArgumentException($"The message is too long for a WhatsApp link ({link.Length} characters once encoded, at most {MaxLinkLength}).",nameof(text));
        return link;
    }

    /// <summary>Opens WhatsApp and returns what was opened. Does not send anything.</summary>
    public static string Open(string? phone=null,string? text=null)
    {
        var link=BuildLink(phone,text);
        if(OperatingSystem.IsWindows())
        {
            // Without a handler Windows would show a "get an app" dialog instead of failing.
            using(var key=Registry.ClassesRoot.OpenSubKey("whatsapp"))
                if(key?.GetValue("URL Protocol") is null)throw NotInstalled();
            Process.Start(new ProcessStartInfo(link){UseShellExecute=true})?.Dispose();
        }
        else if(OperatingSystem.IsMacOS())
        {
            using var open=Process.Start(new ProcessStartInfo("/usr/bin/open"){ArgumentList={link},RedirectStandardError=true})!;
            open.StandardError.ReadToEnd();open.WaitForExit();
            if(open.ExitCode!=0)throw NotInstalled();
        }
        else throw new PlatformNotSupportedException("WhatsApp has a desktop app for Windows and macOS only. Open https://web.whatsapp.com in the browser instead.");

        var target=string.IsNullOrWhiteSpace(phone)?"":$" for the chat with +{NormalizePhone(phone)}";
        return $"Asked WhatsApp to open{target}."+(string.IsNullOrWhiteSpace(text)?"":" The message is only prefilled, not sent: the user must press Send.");
    }

    private static string NormalizePhone(string phone)
    {
        var value=phone.Trim();
        var digits=new string(value.Where(c=>c is >='0' and <='9').ToArray());
        if(value.Where((c,i)=>!(c is (>='0' and <='9') or ' ' or '-' or '.' or '(' or ')'||c=='+'&&i==0)).Any())
            throw new ArgumentException("The phone number may contain only digits, spaces, dashes, dots, parentheses and a leading +.",nameof(phone));
        if(digits.StartsWith("00",StringComparison.Ordinal))digits=digits[2..];
        if(digits.StartsWith('0')||digits.Length is <7 or >15)
            throw new ArgumentException("Give the phone number in international form with the country code, for example +90 5xx xxx xx xx.",nameof(phone));
        return digits;
    }

    private static InvalidOperationException NotInstalled()=>new("The WhatsApp desktop app is not installed (nothing handles whatsapp: links). Install it from https://www.whatsapp.com/download, or open https://web.whatsapp.com in the browser.");
}
