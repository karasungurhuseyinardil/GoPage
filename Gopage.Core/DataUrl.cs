using System.Net;
using System.Text;

namespace Gopage.Core;

/// <summary>Turns a data: URL into an HTML document, for browsers that refuse to navigate extension-controlled tabs to data: URLs.</summary>
public static class DataUrl
{
    /// <summary>Returns the HTML to show for <paramref name="url"/>, or null when the media type cannot be shown as a page.</summary>
    public static string? ToHtml(string url)
    {
        if(!url.StartsWith("data:",StringComparison.OrdinalIgnoreCase))return null;
        var comma=url.IndexOf(',');
        if(comma<0)return null;
        var meta=url[5..comma].Split(';',StringSplitOptions.TrimEntries);
        var mediaType=string.IsNullOrEmpty(meta[0])?"text/plain":meta[0].ToLowerInvariant();
        var base64=meta.Skip(1).Any(m=>m.Equals("base64",StringComparison.OrdinalIgnoreCase));
        var charset=meta.Skip(1).Select(m=>m.Split('=',2)).FirstOrDefault(kv=>kv.Length==2&&kv[0].Equals("charset",StringComparison.OrdinalIgnoreCase))?[1];
        if(mediaType.StartsWith("image/",StringComparison.Ordinal))return $"<!DOCTYPE html><html><body style=\"margin:0\"><img src=\"{WebUtility.HtmlEncode(url)}\"></body></html>";
        var payload=url[(comma+1)..];
        string text;
        if(base64)
        {
            byte[] bytes;
            try{bytes=Convert.FromBase64String(Uri.UnescapeDataString(payload));}catch(FormatException){return null;}
            Encoding encoding;
            try{encoding=charset is null?Encoding.UTF8:Encoding.GetEncoding(charset);}catch(ArgumentException){encoding=Encoding.UTF8;}
            text=encoding.GetString(bytes);
        }
        else text=Uri.UnescapeDataString(payload);
        return mediaType switch
        {
            "text/html" or "application/xhtml+xml"=>text,
            "text/plain" or "text/css" or "text/javascript" or "application/json" or "application/javascript"=>$"<!DOCTYPE html><html><body><pre>{WebUtility.HtmlEncode(text)}</pre></body></html>",
            "image/svg+xml"=>text,
            _=>null
        };
    }
}
