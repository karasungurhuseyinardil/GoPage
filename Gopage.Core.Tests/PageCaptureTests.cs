using System.Text.Json;
using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class PageCaptureTests
{
    [Fact]
    public async Task ElementClipScalesCssCoordinatesByBrowserZoom()
    {
        var calls=new List<(string Method,JsonElement Params)>();
        var fakePng=new PngImage(360,450).Encode();
        var pngBase64=Convert.ToBase64String(fakePng);
        await using var cdp=CdpClient.FromTransport((method,parameters,_)=>
        {
            using var doc=JsonDocument.Parse(parameters);
            calls.Add((method,doc.RootElement.Clone()));
            if(method=="Runtime.evaluate")
            {
                var expr=doc.RootElement.GetProperty("expression").GetString()!;
                var value=expr switch
                {
                    var s when s.Contains("scrollX,y:scrollY})")=>"{\"x\":0,\"y\":0}",
                    var s when s.Contains("querySelectorAll('img[loading=\"lazy\"]')")=>"0",
                    var s when s.Contains("window.__gopageCapture = outer")=>"[{\"tag\":\"form\",\"label\":\"\",\"src\":\"\"}]",
                    var s when s.Contains("b.left + scrollX")=>"{\"x\":694,\"y\":295,\"w\":320,\"h\":400}",
                    var s when s.Contains("document.documentElement.clientWidth")=>"{\"x\":0,\"y\":0,\"w\":1707,\"h\":960,\"r\":1.125}",
                    _=>"null"
                };
                return Task.FromResult(WrapEvalResult(value));
            }
            if(method=="Page.getLayoutMetrics")
            {
                return Task.FromResult(JsonDocument.Parse("{\"cssVisualViewport\":{\"clientWidth\":1706.67,\"clientHeight\":960,\"zoom\":0.9}}").RootElement.Clone());
            }
            if(method=="Page.captureScreenshot")
            {
                return Task.FromResult(JsonDocument.Parse($"{{\"data\":\"{pngBase64}\"}}").RootElement.Clone());
            }
            return Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone());
        });

        var element=await PageCapture.ElementAsync(cdp,"form");

        Assert.Equal(360,PngImage.Decode(element.Png).Width);
        Assert.Equal(450,PngImage.Decode(element.Png).Height);
        var shot=calls.Single(c=>c.Method=="Page.captureScreenshot").Params;
        var clip=shot.GetProperty("clip");
        Assert.Equal(694*0.9,clip.GetProperty("x").GetDouble(),3);
        Assert.Equal(295*0.9,clip.GetProperty("y").GetDouble(),3);
        Assert.Equal(320*0.9,clip.GetProperty("width").GetDouble(),3);
        Assert.Equal(400*0.9,clip.GetProperty("height").GetDouble(),3);
        Assert.Equal(1,clip.GetProperty("scale").GetDouble(),6);
    }

    [Fact]
    public async Task MultiTileCaptureScalesEveryTileByZoomAndStitchesWithoutSkippingSnappedScrolls()
    {
        var clips=new List<(double X,double Y,double W,double H)>();
        await using var cdp=CdpClient.FromTransport((method,parameters,_)=>
        {
            using var doc=JsonDocument.Parse(parameters);
            if(method=="Runtime.evaluate")
            {
                var expr=doc.RootElement.GetProperty("expression").GetString()!;
                string value;
                if(expr.Contains("scrollX,y:scrollY})"))value="{\"x\":0,\"y\":0}";
                else if(expr.Contains("querySelectorAll('img[loading=\"lazy\"]')"))value="0";
                else if(expr.Contains("scrollWidth"))value="{\"w\":300,\"h\":1000,\"r\":1.125}";
                else if(expr.Contains("document.documentElement.clientWidth"))value="{\"x\":0,\"y\":0,\"w\":300,\"h\":600,\"r\":1.125}";
                else if(expr.Contains("scrollTo(0, 0)"))value="{\"x\":0,\"y\":0}";
                else if(expr.Contains("scrollTo(0, 599)"))value="{\"x\":0,\"y\":599.44}";
                else value="null";
                return Task.FromResult(WrapEvalResult(value));
            }
            if(method=="Page.getLayoutMetrics")
                return Task.FromResult(JsonDocument.Parse("{\"cssVisualViewport\":{\"clientWidth\":300,\"clientHeight\":600,\"zoom\":0.9}}").RootElement.Clone());
            if(method=="Page.captureScreenshot")
            {
                var clip=doc.RootElement.GetProperty("clip");
                clips.Add((clip.GetProperty("x").GetDouble(),clip.GetProperty("y").GetDouble(),clip.GetProperty("width").GetDouble(),clip.GetProperty("height").GetDouble()));
                var h=(int)Math.Round(clip.GetProperty("height").GetDouble()*1.25);
                var w=(int)Math.Round(clip.GetProperty("width").GetDouble()*1.25);
                var png=Convert.ToBase64String(new PngImage(w,h).Encode());
                return Task.FromResult(JsonDocument.Parse($"{{\"data\":\"{png}\"}}").RootElement.Clone());
            }
            return Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone());
        });

        var shot=await PageCapture.FullPageShotAsync(cdp);

        Assert.Equal(2,clips.Count);
        Assert.Equal(0,clips[0].Y,3);
        Assert.Equal(600*0.9,clips[0].H,3);
        Assert.Equal(600*0.9,clips[1].Y,3);
        Assert.Equal(400*0.9,clips[1].H,3);
        var decoded=PngImage.Decode(shot.Png);
        Assert.Equal(338,decoded.Width);
        Assert.Equal(1125,decoded.Height);
    }

    [Fact]
    public async Task ElementClipFallsBackToScaleOneWhenLayoutMetricsFails()
    {
        var clips=new List<JsonElement>();
        var pngBase64=Convert.ToBase64String(new PngImage(100,80).Encode());
        await using var cdp=CdpClient.FromTransport((method,parameters,_)=>
        {
            using var doc=JsonDocument.Parse(parameters);
            if(method=="Runtime.evaluate")
            {
                var expr=doc.RootElement.GetProperty("expression").GetString()!;
                var value=expr switch
                {
                    var s when s.Contains("scrollX,y:scrollY})")=>"{\"x\":0,\"y\":0}",
                    var s when s.Contains("querySelectorAll('img[loading=\"lazy\"]')")=>"0",
                    var s when s.Contains("window.__gopageCapture = outer")=>"[{\"tag\":\"div\",\"label\":\"\",\"src\":\"\"}]",
                    var s when s.Contains("b.left + scrollX")=>"{\"x\":10,\"y\":20,\"w\":100,\"h\":80}",
                    var s when s.Contains("document.documentElement.clientWidth")=>"{\"x\":0,\"y\":0,\"w\":800,\"h\":600,\"r\":1}",
                    _=>"null"
                };
                return Task.FromResult(WrapEvalResult(value));
            }
            if(method=="Page.getLayoutMetrics")throw new InvalidOperationException("unsupported");
            if(method=="Page.captureScreenshot")
            {
                clips.Add(doc.RootElement.GetProperty("clip").Clone());
                return Task.FromResult(JsonDocument.Parse($"{{\"data\":\"{pngBase64}\"}}").RootElement.Clone());
            }
            return Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone());
        });

        await PageCapture.ElementAsync(cdp,"div");

        var clip=Assert.Single(clips);
        Assert.Equal(10,clip.GetProperty("x").GetDouble(),6);
        Assert.Equal(20,clip.GetProperty("y").GetDouble(),6);
        Assert.Equal(100,clip.GetProperty("width").GetDouble(),6);
        Assert.Equal(80,clip.GetProperty("height").GetDouble(),6);
    }

    private static JsonElement WrapEvalResult(string value)
    {
        var json=JsonSerializer.Serialize(new{result=new{type="string",value}});
        return JsonDocument.Parse(json).RootElement.Clone();
    }
}
