using System.Net;
using System.Text;
using System.Text.Json;
using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class WhatsAppGatewayTests:IDisposable
{
    private const string Key="swr_test",Group="120363000000000001@g.us";
    private readonly string folder=Directory.CreateTempSubdirectory("gopage-gw-").FullName;
    private readonly HttpListener server=new();
    private readonly string url;
    private readonly List<(string Id,DateTime Time,string? Text)> messages=[];
    private string? status="WORKING";
    private string Exports=>Path.Combine(folder,"exports");
    private string Config=>Path.Combine(folder,"whatsapp.json");
    private string KeyFile=>Path.Combine(folder,"key.txt");

    public WhatsAppGatewayTests()
    {
        File.WriteAllText(KeyFile,Key+"\n");Directory.CreateDirectory(Exports);
        var probe=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);probe.Start();var port=((IPEndPoint)probe.LocalEndpoint).Port;probe.Stop();
        url=$"http://127.0.0.1:{port}/";server.Prefixes.Add(url);server.Start();_=Task.Run(ServeAsync);
        for(var i=0;i<1200;i++)messages.Add(($"M{i}",new DateTime(2026,3,1).AddMinutes(i),i==700?"Section access YETKİSİ":$"mesaj {i}"));
        messages.Add(("R",new DateTime(2026,3,5),null));
    }
    public void Dispose(){server.Close();Directory.Delete(folder,true);}

    private async Task ServeAsync()
    {
        try{while(true)
        {
            var c=await server.GetContextAsync();var q=c.Request.QueryString;int limit=int.Parse(q["limit"]!),offset=int.Parse(q["offset"]!);
            if(c.Request.Headers["X-Api-Key"]!=Key||c.Request.HttpMethod!="GET"){c.Response.StatusCode=403;c.Response.Close();continue;}
            object[] all=c.Request.Url!.AbsolutePath.EndsWith("/messages")
                ?messages.OrderByDescending(m=>m.Time).Select(m=>(object)new{messageId=m.Id,chatId=Group,fromMe=false,participant="905550000001@s.whatsapp.net",pushName=(string?)null,messageType="conversation",text=m.Text,hasMedia=false,timestamp=new DateTimeOffset(m.Time).ToUnixTimeSeconds()}).ToArray()
                :[new{chatId=Group,name="Qlik Destek",isGroup=true,lastMessageTimestamp=1772355600L},new{chatId="1@g.us",name="Aile 1",isGroup=true,lastMessageTimestamp=0L},new{chatId="2@g.us",name="Aile 2",isGroup=true,lastMessageTimestamp=1L}];
            if(status is not null)c.Response.AddHeader("X-Session-Status",status);
            await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(all.Skip(offset).Take(limit))));c.Response.Close();
        }}catch(Exception ex) when(ex is HttpListenerException or ObjectDisposedException or InvalidOperationException){}
    }
    private Task<string> Connect()=>WhatsAppGateway.ConnectAsync(new(url,KeyFile),Config);
    private Task<string> Search(string chat,string query)=>WhatsAppSearcher.SearchAsync(new(chat,query),Exports,Config);

    [Fact]
    public async Task SearchesEveryPageOfAGroup()
    {
        Assert.Contains("3 chats",await Connect());
        Assert.DoesNotContain(Key,File.ReadAllText(Config));
        var r=await Search("qlik","yetki|erişim");
        Assert.Contains("1 matches",r);Assert.Contains("up to date",r);Assert.Contains("1200 messages",r);
        Assert.Contains("> 2026-03-01 11:40 +905550000001: Section access YETKİSİ",r);
        Assert.Contains("  2026-03-01 11:39 +905550000001: mesaj 699",r);
        var list=await WhatsAppSearcher.ListAsync(Exports,Config);
        Assert.Contains("Qlik Destek  (group, last message 2026-03-01)",list);Assert.Contains("Aile 1  (group, no messages stored yet)",list);
    }

    [Fact]
    public async Task AddsOlderMessagesFromTheExportOnce()
    {
        await Connect();
        File.WriteAllText(Path.Combine(Exports,"Qlik.txt"),"14.03.2025 09:12 - Ali: yetki verelim\n01.03.2026 11:40 - Ali: Section access YETKİSİ");
        var r=await Search("Qlik","yetki");
        Assert.Contains("2 matches",r);Assert.Contains("2025-03-14 09:12 Ali",r);Assert.Contains("1 older ones",r);
    }

    [Fact]
    public async Task SaysWhenTheAnswerIsNotLive()
    {
        await Connect();
        status="STOPPED";Assert.Contains("newest messages may be missing",await Search("qlik","yetki"));
        status=null;Assert.Contains("too old",(await Assert.ThrowsAsync<WhatsAppGatewayException>(()=>Search("qlik","yetki"))).Message);
        server.Stop();
        Assert.Contains("Start SafeWA",(await Assert.ThrowsAsync<WhatsAppGatewayException>(()=>Search("qlik","yetki"))).Message);
        File.WriteAllText(Path.Combine(Exports,"Qlik.txt"),"14.03.2025 09:12 - Ali: yetki verelim");
        Assert.StartsWith("WARNING",await Search("qlik","yetki"));
    }

    [Fact]
    public async Task NeverGuessesBetweenChats()
    {
        await Connect();
        Assert.Contains("'Aile 2' (2@g.us)",(await Assert.ThrowsAsync<ArgumentException>(()=>Search("aile","x"))).Message);
        await Assert.ThrowsAsync<KeyNotFoundException>(()=>Search("yok","x"));
        Assert.Contains("Aile 2",await Search("2@g.us","yetki"));
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("http://192.168.1.5:3000")]
    [InlineData("http://127.0.0.1.evil.example:3000")]
    [InlineData("http://user@127.0.0.1:3000")]
    [InlineData("localhost:3000")]
    public void OnlyTalksToThisComputer(string address)=>Assert.Throws<ArgumentException>(()=>WhatsAppGateway.CheckUrl(address));

    [Fact]
    public async Task RejectedKeyIsNotSaved()
    {
        File.WriteAllText(KeyFile,"wrong");
        Assert.Contains("refused the key",(await Assert.ThrowsAsync<WhatsAppGatewayException>(Connect)).Message);
        Assert.False(File.Exists(Config));
    }
}
