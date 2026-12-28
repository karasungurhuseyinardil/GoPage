using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gopage.Core;

/// <summary>Where SafeWA runs. Only the path of the key file is stored, never the key.</summary>
public sealed record WhatsAppGatewayConfig(string Url,string KeyFile,string Session="default");

public sealed record WhatsAppChat(string Id,string Name,bool IsGroup,DateTime LastMessage);

public sealed class WhatsAppGatewayException(string message,Exception? inner=null):Exception(message,inner);

/// <summary>Reads chats and messages from a SafeWA gateway on this computer. It only sends GET requests.</summary>
public sealed class WhatsAppGateway:IDisposable
{
    private const int PageSize=500,MaxMessages=200_000;
    private readonly HttpClient http;
    private readonly string session;

    /// <summary>The gateway's session status from its last answer; anything but WORKING means new messages are not arriving.</summary>
    public string Status{get;private set;}="";
    public bool Working=>Status is "WORKING";

    public static string DefaultConfig=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".gopage","whatsapp.json");

    public WhatsAppGateway(WhatsAppGatewayConfig config)
    {
        var url=CheckUrl(config.Url);
        if(!File.Exists(config.KeyFile))throw new WhatsAppGatewayException($"The SafeWA key file '{config.KeyFile}' does not exist. Start the updated SafeWA once; it creates data\\.read-api-key.txt.");
        // No proxy and no redirects: the key and the messages must not leave this computer.
        http=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){BaseAddress=url,Timeout=TimeSpan.FromSeconds(30)};
        http.DefaultRequestHeaders.Add("X-Api-Key",File.ReadAllText(config.KeyFile).Trim());
        session=config.Session;
    }

    internal static Uri CheckUrl(string url)=>
        Uri.TryCreate(url,UriKind.Absolute,out var uri)&&uri.Scheme=="http"&&uri.IsLoopback&&uri.UserInfo.Length==0
            ?new Uri(uri.GetLeftPart(UriPartial.Authority)):throw new ArgumentException("The SafeWA address must be on this computer, for example http://127.0.0.1:3000.");

    public static WhatsAppGatewayConfig? ReadConfig(string? file=null)
    {
        file??=DefaultConfig;
        return File.Exists(file)?JsonSerializer.Deserialize(File.ReadAllText(file),WhatsAppGatewayJsonContext.Default.WhatsAppGatewayConfig):null;
    }

    /// <summary>Tests the connection and then remembers it.</summary>
    public static async Task<string> ConnectAsync(WhatsAppGatewayConfig config,string? file=null,CancellationToken ct=default)
    {
        config=config with{Url=CheckUrl(config.Url).ToString(),KeyFile=Path.GetFullPath(config.KeyFile)};
        using var gateway=new WhatsAppGateway(config);
        var chats=await gateway.ListChatsAsync(ct);
        file??=DefaultConfig;Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file,JsonSerializer.Serialize(config,WhatsAppGatewayJsonContext.Default.WhatsAppGatewayConfig),ct);
        return $"Connected to SafeWA: {chats.Count} chats, {chats.Count(c=>c.IsGroup)} of them groups. WhatsApp session: {gateway.Status}.";
    }

    public async Task<IReadOnlyList<WhatsAppChat>> ListChatsAsync(CancellationToken ct=default)
    {
        var chats=new Dictionary<string,WhatsAppChat>();
        await foreach(var c in PagesAsync("chats",100_000,ct))
        {
            var id=Text(c,"chatId");
            if(id is null or "status@broadcast")continue;
            chats.TryAdd(id,new(id,Text(c,"name")??id,c.GetProperty("isGroup").GetBoolean(),Local(c.GetProperty("lastMessageTimestamp").GetInt64())));
        }
        return chats.Values.ToList();
    }

    /// <summary>All stored messages of the chat, oldest first.</summary>
    internal async Task<List<WhatsAppMessage>> ReadMessagesAsync(string chatId,CancellationToken ct=default)
    {
        // A message arriving between two pages shifts the offsets, so the same one can come twice.
        var seen=new HashSet<string>();var found=new List<WhatsAppMessage>();
        await foreach(var m in PagesAsync($"chats/{Uri.EscapeDataString(chatId)}/messages",MaxMessages,ct))
        {
            if(!seen.Add(Text(m,"messageId")??""))continue;
            var type=Text(m,"messageType")??"";
            var text=Text(m,"text")??(m.GetProperty("hasMedia").GetBoolean()?$"<{type.Replace("Message","")}>":null);
            if(text is null)continue; // Reactions, deletions and other events without content.
            var sender=m.GetProperty("fromMe").GetBoolean()?"Me":Text(m,"pushName")??Number(Text(m,"participant")??chatId);
            found.Add(new(Local(m.GetProperty("timestamp").GetInt64()),sender,text));
        }
        found.Reverse();
        return found;
    }

    private static string Number(string jid)=>jid.EndsWith("@s.whatsapp.net",StringComparison.Ordinal)?"+"+jid[..jid.IndexOf('@')]:jid.Split('@')[0];
    private static DateTime Local(long seconds)=>DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
    private static string? Text(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String&&v.GetString() is {Length:>0} s?s:null;

    private async IAsyncEnumerable<JsonElement> PagesAsync(string path,int max,[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for(var offset=0;offset<max;offset+=PageSize)
        {
            using var page=await GetAsync(string.Create(CultureInfo.InvariantCulture,$"api/{Uri.EscapeDataString(session)}/{path}?limit={PageSize}&offset={offset}"),ct);
            foreach(var e in page.RootElement.EnumerateArray())yield return e;
            if(page.RootElement.GetArrayLength()<PageSize)yield break;
        }
    }

    private async Task<JsonDocument> GetAsync(string path,CancellationToken ct)
    {
        HttpResponseMessage response;
        try{response=await http.GetAsync(path,ct);}
        catch(Exception ex) when(ex is HttpRequestException or TaskCanceledException&&!ct.IsCancellationRequested)
        {throw new WhatsAppGatewayException($"SafeWA does not answer at {http.BaseAddress}. Start SafeWA and try again.",ex);}
        using(response)
        {
            if(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)throw new WhatsAppGatewayException("SafeWA refused the key. Restart SafeWA with the updated version, or connect again with its data\\.read-api-key.txt.");
            if(response.StatusCode==HttpStatusCode.NotFound)throw new WhatsAppGatewayException($"SafeWA has no session '{session}'. Link WhatsApp in SafeWA first.");
            if(!response.IsSuccessStatusCode)throw new WhatsAppGatewayException($"SafeWA answered with HTTP {(int)response.StatusCode}.");
            // Versions without paging ignore the offset and would return the same page forever.
            if(!response.Headers.TryGetValues("X-Session-Status",out var status))throw new WhatsAppGatewayException("This SafeWA version is too old for GoPage. Restart it with the updated version.");
            Status=status.First();
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct),cancellationToken:ct);
        }
    }

    public void Dispose()=>http.Dispose();
}

/// <summary>Searches live messages from SafeWA when it is connected, completed by exported chats.</summary>
public static class WhatsAppSearcher
{
    public static async Task<string> ListAsync(string? folder=null,string? config=null,CancellationToken ct=default)
    {
        if(WhatsAppGateway.ReadConfig(config) is not { } c)return WhatsAppExports.List(folder);
        string live;
        try
        {
            using var gateway=new WhatsAppGateway(c);var chats=await gateway.ListChatsAsync(ct);
            live=$"Live chats from SafeWA (WhatsApp session: {gateway.Status}):\n"+string.Join('\n',chats.OrderByDescending(x=>x.LastMessage).Select(x=>$"{x.Name}  ({(x.IsGroup?"group":"person")}, {(x.LastMessage.Year>1970?$"last message {x.LastMessage:yyyy-MM-dd}":"no messages stored yet")})"));
        }
        catch(WhatsAppGatewayException ex){live="Live chats are not available: "+ex.Message;}
        return live+"\n\nExported chats:\n"+WhatsAppExports.List(folder);
    }

    public static async Task<string> SearchAsync(WhatsAppSearch search,string? folder=null,string? config=null,CancellationToken ct=default)
    {
        if(WhatsAppGateway.ReadConfig(config) is not { } c)return WhatsAppExports.Search(search,folder);
        WhatsAppExports.CheckCriteria(search);
        WhatsAppChat? chat;List<WhatsAppMessage> live;string note;
        try
        {
            using var gateway=new WhatsAppGateway(c);
            chat=Find(await gateway.ListChatsAsync(ct),search.Chat);
            live=chat is null?[]:await gateway.ReadMessagesAsync(chat.Id,ct);
            note=gateway.Working?"up to date":$"WhatsApp session is {gateway.Status}, so the newest messages may be missing";
        }
        catch(WhatsAppGatewayException ex)
        {
            // An old export must not pass for a live answer.
            if(!WhatsAppExports.HasExport(search.Chat,folder))throw;
            return $"WARNING: only the exported file was searched. {ex.Message}\n"+WhatsAppExports.Search(search,folder);
        }
        if(chat is null)
        {
            if(WhatsAppExports.HasExport(search.Chat,folder))return "Not found among the live chats; the exported file was searched.\n"+WhatsAppExports.Search(search,folder);
            throw new KeyNotFoundException($"No live or exported chat matches '{search.Chat}'. Use whatsapp_list_chats to see the names.");
        }
        var older=0;
        if(WhatsAppExports.HasExport(search.Chat,folder))
        {
            var (_,exported)=WhatsAppExports.Load(search.Chat,folder);
            // Exports only have minutes, so the first live minute is left to the live copy.
            var start=live.Count==0?DateTime.MaxValue:live[0].Time.AddSeconds(-live[0].Time.Second);
            var before=exported.Where(m=>m.Time<start).ToList();older=before.Count;live.InsertRange(0,before);
        }
        if(live.Count==0)return $"Chat: {chat.Name}. SafeWA has no messages of it yet.";
        return WhatsAppExports.Render(live,search,$"Chat: {chat.Name} (live from SafeWA, {note}; {WhatsAppExports.Coverage(live)}{(older>0?$", {older} older ones from the exported file":"")}). Messages before {live[0].Time:yyyy-MM-dd} are not available.");
    }

    internal static WhatsAppChat? Find(IReadOnlyList<WhatsAppChat> chats,string name)
    {
        var wanted=WhatsAppExports.Fold(name).Trim();
        if(wanted.Length==0)throw new ArgumentException("Give the chat name.");
        var found=chats.Where(c=>c.Id==name.Trim()).ToList();
        if(found.Count==0)found=chats.Where(c=>WhatsAppExports.Fold(c.Name).Trim()==wanted).ToList();
        if(found.Count==0)found=chats.Where(c=>WhatsAppExports.Fold(c.Name).Contains(wanted,StringComparison.Ordinal)).ToList();
        if(found.Count>1)throw new ArgumentException($"'{name}' matches several chats: {string.Join(", ",found.Take(15).Select(c=>$"'{c.Name}' ({c.Id})"))}. Give the full name, or the id in parentheses.");
        return found.FirstOrDefault();
    }
}

[JsonSourceGenerationOptions(WriteIndented=true)]
[JsonSerializable(typeof(WhatsAppGatewayConfig))]
internal sealed partial class WhatsAppGatewayJsonContext:JsonSerializerContext{}
