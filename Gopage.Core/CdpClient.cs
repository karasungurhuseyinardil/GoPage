using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gopage.Core;

public sealed record CdpRequest(int id, string method, JsonElement @params, [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? sessionId = null);
public sealed record CdpError(int code, string message);
public sealed record CdpResponse(int id, JsonElement? result, CdpError? error);
[JsonSerializable(typeof(CdpRequest))][JsonSerializable(typeof(CdpResponse))]
internal partial class CdpJsonContext : JsonSerializerContext { }

public sealed class CdpClient : IAsyncDisposable
{
    private readonly ClientWebSocket? socket;
    private readonly CdpClient? owner;
    private int disposed;
    /// <summary>Flat-mode CDP session id when this client is a view over a browser connection.</summary>
    public string? SessionId { get; }
    private readonly ConcurrentDictionary<int,TaskCompletionSource<JsonElement>> pending = new();
    private readonly CancellationTokenSource stop = new();
    private Task reader = Task.CompletedTask;
    private int nextId;
    private readonly SemaphoreSlim sendLock = new(1,1);
    private CdpClient() { socket = new ClientWebSocket(); }
    private CdpClient(CdpClient owner, string sessionId) { this.owner = owner; SessionId = sessionId; }
    private readonly Func<string,string,CancellationToken,Task<JsonElement>>? sender;
    private readonly Func<ValueTask>? onDispose;
    private CdpClient(Func<string,string,CancellationToken,Task<JsonElement>> sender, Func<ValueTask>? onDispose) { this.sender = sender; this.onDispose = onDispose; }
    /// <summary>Creates a client whose commands are carried by <paramref name="sender"/>, e.g. a browser extension bridge.</summary>
    public static CdpClient FromTransport(Func<string,string,CancellationToken,Task<JsonElement>> sender, Func<ValueTask>? onDispose = null) => new(sender, onDispose);
    public static async Task<CdpClient> ConnectAsync(Uri endpoint, CancellationToken ct = default)
    {
        var c = new CdpClient();
        try { await c.socket!.ConnectAsync(endpoint,ct); }
        catch { c.socket!.Dispose(); c.stop.Dispose(); c.sendLock.Dispose(); throw; }
        c.reader=c.ReadLoopAsync(); return c;
    }
    /// <summary>Creates a client that sends commands for <paramref name="sessionId"/> over this browser connection.</summary>
    public CdpClient CreateSession(string sessionId)
    {
        if (owner is not null) throw new InvalidOperationException("Sessions can only be created from a browser connection.");
        return new CdpClient(this, sessionId);
    }
    /// <summary>Attaches to a target in flat mode and returns a client bound to the new session.</summary>
    public async Task<CdpClient> AttachToTargetAsync(string targetId, CancellationToken ct = default)
    {
        var r = await SendAsync("Target.attachToTarget", JsonSerializer.Serialize(new AttachToTargetParams(targetId), CdpDomainJsonContext.Default.AttachToTargetParams), ct);
        return CreateSession(r.GetProperty("sessionId").GetString()!);
    }

    /// <summary>
    /// Longest wait for the answer to one command. Chromium can leave a command unanswered (for example a screenshot
    /// while the window is minimized); without a limit the caller, such as an MCP tool call, would wait forever.
    /// </summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public async Task<JsonElement> SendAsync(string method, string parameters = "{}", CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CommandTimeout);
        try
        {
            return await (sender is not null ? sender(method, parameters, limit.Token) : owner is not null ? owner.SendCoreAsync(method, parameters, SessionId, limit.Token) : SendCoreAsync(method, parameters, null, limit.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The browser did not answer {method} within {CommandTimeout.TotalSeconds:0} s. Is the window minimized, or was the tab closed?");
        }
    }

    private async Task<JsonElement> SendCoreAsync(string method, string parameters, string? sessionId, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextId);
        using var doc = JsonDocument.Parse(parameters);
        var request = new CdpRequest(id,method,doc.RootElement.Clone(),sessionId);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request,CdpJsonContext.Default.CdpRequest);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id,tcs)) throw new InvalidOperationException("Duplicate CDP request id.");
        try
        {
            if (reader.IsCompleted || socket!.State != WebSocketState.Open) throw new WebSocketException("CDP connection closed.");
            await sendLock.WaitAsync(ct);
            try { await socket!.SendAsync(bytes,WebSocketMessageType.Text,true,ct); }
            finally { sendLock.Release(); }
            return await tcs.Task.WaitAsync(ct);
        }
        finally { pending.TryRemove(id,out _); }
    }
    private async Task ReadLoopAsync()
    {
        var socket=this.socket!;
        var buffer=new byte[16*1024];
        try
        {
            while(!stop.IsCancellationRequested && socket.State==WebSocketState.Open)
            {
                using var ms=new MemoryStream(); WebSocketReceiveResult result;
                do { result=await socket.ReceiveAsync(buffer,stop.Token); if(result.MessageType==WebSocketMessageType.Close) return; ms.Write(buffer,0,result.Count); } while(!result.EndOfMessage);
                using var doc=JsonDocument.Parse(ms.ToArray()); var root=doc.RootElement;
                if(!root.TryGetProperty("id",out var idProp)) continue;
                var id=idProp.GetInt32(); if(!pending.TryGetValue(id,out var tcs)) continue;
                if(root.TryGetProperty("error",out var error)) tcs.TrySetException(new InvalidOperationException($"CDP {error.GetProperty("code").GetInt32()}: {error.GetProperty("message").GetString()}"));
                else if(root.TryGetProperty("result",out var value)) tcs.TrySetResult(value.Clone());
                else tcs.TrySetResult(JsonDocument.Parse("{}").RootElement.Clone());
            }
        }
        catch(Exception ex) { foreach(var t in pending.Values) t.TrySetException(ex); return; }
        finally { var closed=new WebSocketException("CDP connection closed."); foreach(var t in pending.Values) t.TrySetException(closed); }
    }
    public Task<JsonElement> NavigateAsync(string url,CancellationToken ct=default) => SendAsync("Page.navigate",JsonSerializer.Serialize(new NavigateParams(url),CdpDomainJsonContext.Default.NavigateParams),ct);
    public async Task WaitForLoadAsync(TimeSpan? timeout=null,CancellationToken ct=default)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct); linked.CancelAfter(timeout??TimeSpan.FromSeconds(30));
        while(true) { var r=await SendAsync("Runtime.evaluate","{\"expression\":\"document.readyState\",\"returnByValue\":true}",linked.Token); if(r.TryGetProperty("result",out var v)&&v.TryGetProperty("value",out var value)&&value.GetString()=="complete") return; await Task.Delay(100,linked.Token); }
    }
    public async Task<string?> EvaluateAsync(string script,CancellationToken ct=default)
    {
        var p=JsonSerializer.Serialize(new EvaluateParams(script),CdpDomainJsonContext.Default.EvaluateParams);
        var r=await SendAsync("Runtime.evaluate",p,ct);
        if(r.TryGetProperty("exceptionDetails",out var error)) throw new InvalidOperationException(error.ToString());
        return r.TryGetProperty("result",out var result)&&result.TryGetProperty("value",out var value)?value.ToString():null;
    }
    public async Task<byte[]> ScreenshotAsync(CancellationToken ct=default)
    => await PageCapture.FullPageAsync(this,ct);
    public Task<JsonElement> ListTargetsAsync(CancellationToken ct=default)=>SendAsync("Target.getTargets", "{}", ct);
    public Task<JsonElement> CreateTargetAsync(string url,CancellationToken ct=default)=>SendAsync("Target.createTarget",JsonSerializer.Serialize(new CreateTargetParams(url),CdpDomainJsonContext.Default.CreateTargetParams),ct);
    public Task<JsonElement> CloseTargetAsync(string targetId,CancellationToken ct=default)=>SendAsync("Target.closeTarget",JsonSerializer.Serialize(new CloseTargetParams(targetId),CdpDomainJsonContext.Default.CloseTargetParams),ct);
    public Task<JsonElement> QuerySelectorAsync(string selector,CancellationToken ct=default)=>SendAsync("Runtime.evaluate",JsonSerializer.Serialize(new EvaluateParams($"document.querySelector({Quote(selector)})?.outerHTML ?? null"),CdpDomainJsonContext.Default.EvaluateParams),ct);
    public async Task ClickAsync(string selector,CancellationToken ct=default)=>_ = await EvaluateAsync($"document.querySelector({Quote(selector)})?.click()",ct);
    public async Task TypeAsync(string selector,string text,CancellationToken ct=default)=>_ = await EvaluateAsync($"(()=>{{const e=document.querySelector({Quote(selector)});if(!e)throw new Error('selector not found');e.focus();e.value={Quote(text)};e.dispatchEvent(new Event('input',{{bubbles:true}}));e.dispatchEvent(new Event('change',{{bubbles:true}}));}})()",ct);
    private static string Quote(string value)=>JsonSerializer.Serialize(value,CdpDomainJsonContext.Default.String);
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        if (sender is not null) { if (onDispose is not null) await onDispose(); return; }
        if (owner is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await owner.SendAsync("Target.detachFromTarget", JsonSerializer.Serialize(new DetachFromTargetParams(SessionId!), CdpDomainJsonContext.Default.DetachFromTargetParams), cts.Token);
            }
            catch { }
            return;
        }
        stop.Cancel();try{socket!.Abort();await reader;}catch{}socket!.Dispose();stop.Dispose();sendLock.Dispose();
    }
}
internal sealed record NavigateParams(string url);
internal sealed record EvaluateParams(string expression,bool returnByValue=true, bool awaitPromise=true);
internal sealed record CreateTargetParams(string url);
internal sealed record CloseTargetParams(string targetId);
internal sealed record AttachToTargetParams(string targetId, bool flatten = true);
internal sealed record DetachFromTargetParams(string sessionId);
internal sealed record TargetIdParams(string targetId);
[JsonSerializable(typeof(NavigateParams))][JsonSerializable(typeof(EvaluateParams))][JsonSerializable(typeof(CreateTargetParams))][JsonSerializable(typeof(CloseTargetParams))][JsonSerializable(typeof(AttachToTargetParams))][JsonSerializable(typeof(DetachFromTargetParams))][JsonSerializable(typeof(TargetIdParams))][JsonSerializable(typeof(string))]
internal partial class CdpDomainJsonContext:JsonSerializerContext{}
