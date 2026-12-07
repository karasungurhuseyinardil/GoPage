using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class ExtensionBridgeTests
{
    [Fact]
    public void EmbeddedManifestKeyProducesTheRegisteredExtensionId()
    {
        Assert.Equal(ExtensionBridge.ExtensionId,ExtensionInstaller.EmbeddedExtensionId());
    }

    [Fact]
    public async Task NativeFramesRoundTrip()
    {
        using var ms=new MemoryStream();
        var body=Encoding.UTF8.GetBytes("{\"a\":1}");
        ms.Write(BitConverter.GetBytes(body.Length));ms.Write(body);ms.Position=0;
        Assert.Equal(body,await ExtensionBridgeHost.ReadNativeAsync(ms,CancellationToken.None));
        Assert.Null(await ExtensionBridgeHost.ReadNativeAsync(ms,CancellationToken.None));
    }

    [Fact]
    public async Task HostRelaysCommandsAndDetachesTabsOfDisconnectedClients()
    {
        var pipeName="gopage-test-"+Guid.NewGuid().ToString("N");
        using var toHost=new AnonymousPipeServerStream(PipeDirection.Out);
        using var hostIn=new AnonymousPipeClientStream(PipeDirection.In,toHost.ClientSafePipeHandle);
        using var fromHost=new AnonymousPipeServerStream(PipeDirection.In);
        using var hostOut=new AnonymousPipeClientStream(PipeDirection.Out,fromHost.ClientSafePipeHandle);
        var seen=new ConcurrentQueue<string>();
        var detached=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Fake extension: answers like background.js would.
        var fake=Task.Run(async()=>
        {
            while(await ExtensionBridgeHost.ReadNativeAsync(fromHost,cts.Token) is { } frame)
            {
                using var doc=JsonDocument.Parse(frame);var root=doc.RootElement;
                var id=root.GetProperty("id").GetInt64();var method=root.GetProperty("method").GetString()!;
                seen.Enqueue(method);
                var result=method switch
                {
                    "ping"=>"{\"version\":\"test\",\"userAgent\":\"fake\"}",
                    "cdp"=>root.GetProperty("params").GetProperty("method").GetString()=="Runtime.evaluate"?"{\"result\":{\"type\":\"string\",\"value\":\"hi\"}}":"{}",
                    _=>"{}"
                };
                if(method=="debugger.detach")detached.TrySetResult();
                var reply=Encoding.UTF8.GetBytes($"{{\"id\":{id},\"result\":{result}}}");
                await toHost.WriteAsync(BitConverter.GetBytes(reply.Length),cts.Token);await toHost.WriteAsync(reply,cts.Token);await toHost.FlushAsync(cts.Token);
            }
        });
        var host=new ExtensionBridgeHost(hostIn,hostOut,pipeName);
        var hostTask=host.RunAsync(cts.Token);

        var bridge=await ExtensionBridge.ConnectAsync(TimeSpan.FromSeconds(5),cts.Token,pipeName);
        Assert.Equal("test",(await bridge.PingAsync(cts.Token)).GetProperty("version").GetString());
        var cdp=await bridge.AttachDebuggerAsync(5,cts.Token);
        Assert.Equal("hi",await cdp.EvaluateAsync("'hi'",cts.Token));

        // A second client attaching the same tab must not cause a second attach in the browser.
        var other=await ExtensionBridge.ConnectAsync(TimeSpan.FromSeconds(5),cts.Token,pipeName);
        await other.AttachDebuggerAsync(5,cts.Token);
        Assert.Equal(1,seen.Count(m=>m=="debugger.attach"));

        // Dropping the first client keeps the tab attached for the second; dropping the second detaches it.
        await bridge.DisposeAsync();
        await Task.Delay(300,cts.Token);
        Assert.DoesNotContain("debugger.detach",seen);
        await other.DisposeAsync();
        await detached.Task.WaitAsync(cts.Token);

        cts.Cancel();
        try{await hostTask;}catch(OperationCanceledException){}
        try{await fake;}catch(OperationCanceledException){}catch(IOException){}
    }
}

public sealed class ExtensionBridgeUrlRulesTests
{
    [Theory]
    [InlineData("https://example.com",true)]
    [InlineData("about:blank",true)]
    [InlineData("data:text/html,<h1>x</h1>",false)]
    [InlineData("file:///C:/x.html",true)]
    [InlineData("javascript:alert(1)",false)]
    public void ExtensionNavigationRules(string url,bool expected)=>Assert.Equal(expected,ExtensionBridge.ExtensionCanNavigate(url));

    [Theory]
    [InlineData("chrome://newtab/",true)]
    [InlineData("edge://settings",true)]
    [InlineData("about:blank",false)]
    [InlineData("about:version",true)]
    [InlineData("https://chromewebstore.google.com/detail/x",true)]
    [InlineData("https://example.com",false)]
    [InlineData("",true)]
    public void RestrictedUrls(string url,bool expected)=>Assert.Equal(expected,ExtensionBridge.IsRestrictedUrl(url));
}

public sealed class DataUrlTests
{
    [Fact]
    public void PercentEncodedHtmlIsDecoded()=>Assert.Equal("<h1>çalışıyor</h1>",DataUrl.ToHtml("data:text/html;charset=utf-8,%3Ch1%3E%C3%A7al%C4%B1%C5%9F%C4%B1yor%3C/h1%3E"));

    [Fact]
    public void RawHtmlIsKept()=>Assert.Equal("<title>T</title><h1 id=x>a b</h1>",DataUrl.ToHtml("data:text/html,<title>T</title><h1 id=x>a b</h1>"));

    [Fact]
    public void Base64HtmlIsDecoded()=>Assert.Equal("<p>hi</p>",DataUrl.ToHtml("data:text/html;base64,"+Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("<p>hi</p>"))));

    [Fact]
    public void PlainTextIsEscapedIntoPre()=>Assert.Contains("<pre>a &lt; b</pre>",DataUrl.ToHtml("data:,a%20%3C%20b"));

    [Fact]
    public void UnsupportedTypesReturnNull()=>Assert.Null(DataUrl.ToHtml("data:application/octet-stream;base64,AAAA"));
}

public sealed class ExtensionPackagingTests
{
    [Fact]
    public void EveryFileReferencedByTheManifestIsEmbedded()
    {
        var assembly=typeof(ExtensionInstaller).Assembly;
        var embedded=assembly.GetManifestResourceNames().ToHashSet();
        using var stream=assembly.GetManifestResourceStream("Gopage.Extension.manifest.json")!;
        using var doc=JsonDocument.Parse(stream);var root=doc.RootElement;
        var referenced=new List<string>{root.GetProperty("background").GetProperty("service_worker").GetString()!};
        referenced.AddRange(root.GetProperty("icons").EnumerateObject().Select(p=>p.Value.GetString()!));
        referenced.AddRange(root.GetProperty("action").GetProperty("default_icon").EnumerateObject().Select(p=>p.Value.GetString()!));
        foreach(var file in referenced.Distinct())
            Assert.Contains("Gopage.Extension."+file.Replace('/','.'),embedded);
    }

    [Fact]
    public void StorePackageHasEveryFileAndNoManifestKey()
    {
        var zipPath=Path.Combine(Path.GetTempPath(),$"gopage-pack-{Guid.NewGuid():N}.zip");
        try
        {
            ExtensionInstaller.PackForStore(zipPath);
            using var zip=System.IO.Compression.ZipFile.OpenRead(zipPath);
            var names=zip.Entries.Select(e=>e.FullName).ToHashSet();
            Assert.Contains("manifest.json",names);
            Assert.Contains("background.js",names);
            Assert.Contains("icons/icon128.png",names);
            using var manifest=JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
            Assert.False(manifest.RootElement.TryGetProperty("key",out _),"Stores reject a manifest with a key.");
            Assert.Equal("Gopage Bridge",manifest.RootElement.GetProperty("name").GetString());
        }
        finally{File.Delete(zipPath);}
    }

    [Theory]
    [InlineData("chrome-extension://bhmcogofifignjdkapbmhnkagbbebgkg/",true)]
    [InlineData("chrome-extension://bhmcogofifignjdkapbmhnkagbbebgkg",true)]
    [InlineData("chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/",false)]
    [InlineData("https://bhmcogofifignjdkapbmhnkagbbebgkg/",false)]
    [InlineData("chrome-extension://BHMCOGOFIFIGNJDKAPBMHNKAGBBEBGKG/",false)]
    public void OnlyKnownExtensionOriginsAreAllowed(string origin,bool allowed)
    {
        Assert.Equal(allowed,ExtensionBridge.IsAllowedOrigin(origin));
    }

    [Theory]
    [InlineData("bhmcogofifignjdkapbmhnkagbbebgkg",true)]
    [InlineData("bhmcogofifignjdkapbmhnkagbbebgk",false)]
    [InlineData("bhmcogofifignjdkapbmhnkagbbebgkz",false)]
    [InlineData("../../evil/path/aaaaaaaaaaaaaaaa",false)]
    public void ExtensionIdValidation(string id,bool valid)
    {
        Assert.Equal(valid,ExtensionInstaller.IsValidExtensionId(id));
    }
}
