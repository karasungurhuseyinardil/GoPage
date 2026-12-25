using System.IO.Compression;
using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class WhatsAppExportsTests:IDisposable
{
    private readonly string folder=Directory.CreateTempSubdirectory("gopage-wa-").FullName;
    public void Dispose()=>Directory.Delete(folder,true);

    private const string Android="""
        05.01.2025 09:00 - Mesajlar uçtan uca şifrelidir.
        05.01.2025 09:01 - Ayşe: Günaydın
        06.01.2025 10:15 - Mehmet Can: YETKİLENDİRME bitti mi?
        Not: liste ekte
        06.01.2025 10:20 - Ayşe: Evet
        07.01.2025 11:00 - Ayşe: Toplantı 14:30'da
        08.01.2025 11:00 - Ayşe: Öğle yemeği
        09.01.2025 11:00 - Ayşe: Tamam
        10.02.2026 12:00 - Mehmet Can: Section access yetkisi açıldı
        """;

    private void Save(string name,string text)=>File.WriteAllText(Path.Combine(folder,name),text);

    [Fact]
    public void ParsesAndroidExport()
    {
        var m=WhatsAppExports.Parse(Android);
        Assert.Equal(8,m.Count);
        Assert.Null(m[0].Sender);
        Assert.Equal(new(new(2025,1,6,10,15,0),"Mehmet Can","YETKİLENDİRME bitti mi?\nNot: liste ekte"),m[2]);
        Assert.Equal("Toplantı 14:30'da",m[4].Text);
    }

    [Theory]
    [InlineData("\u200e[12.03.2025 14:05:33] Ali: \u200eselam","2025-03-12 14:05")]
    [InlineData("12.03.2025, 14:05 - Ali: selam","2025-03-12 14:05")]
    [InlineData("3/4/25, 2:05\u202fPM - Ali: selam","2025-03-04 14:05")]
    [InlineData("3/4/25, 12:05 AM - Ali: selam","2025-03-04 00:05")]
    [InlineData("04/03/2025, 14:05 - Ali: selam","2025-03-04 14:05")]
    [InlineData("4.03.2025 ÖS 2:05 - Ali: selam",null)]
    [InlineData("4.03.2025 2:05 ÖS - Ali: selam","2025-03-04 14:05")]
    [InlineData("2025-03-04 14:05 - Ali: selam","2025-03-04 14:05")]
    public void ParsesDateFormats(string line,string? time)
    {
        var m=WhatsAppExports.Parse(line);
        if(time is null){Assert.Empty(m);return;}
        Assert.Equal((time,"Ali","selam"),(m.Single().Time.ToString("yyyy-MM-dd HH:mm",System.Globalization.CultureInfo.InvariantCulture),m[0].Sender,m[0].Text));
    }

    [Fact]
    public void UnambiguousDatesDecideTheOrder()
    {
        Assert.Equal(new DateTime(2025,3,4,9,0,0),WhatsAppExports.Parse("3/4/25, 09:00 - A: x\n3/25/25, 09:00 - A: y")[0].Time);
        Assert.Equal(new DateTime(2025,4,3,9,0,0),WhatsAppExports.Parse("3/4/25, 9:00 am - A: x\n25/4/25, 9:00 am - A: y")[0].Time);
    }

    [Fact]
    public void FindsWordsInsideWordsWithContextAndDates()
    {
        Save("WhatsApp Sohbeti - Qlik Destek.txt",Android);Save("Aile.txt",Android);
        var all=WhatsAppExports.Search(new("qlik","yetki"),folder);
        Assert.Contains("2 matches",all);
        Assert.Contains("> 2025-01-06 10:15 Mehmet Can: YETKİLENDİRME",all);
        Assert.Contains("  2025-01-06 10:20 Ayşe: Evet",all);
        Assert.Contains("2025-01-05 to 2026-02-10",all);
        var year=WhatsAppExports.Search(new("QLİK","yetki",new(2025,1,1),new(2025,12,31),Context:0),folder);
        Assert.Contains("1 matches",year);Assert.DoesNotContain("Section access",year);Assert.DoesNotContain("Evet",year);
        Assert.Contains("2 matches",WhatsAppExports.Search(new("qlik","access yetki|yemeği"),folder));
        Assert.Contains("2 matches",WhatsAppExports.Search(new("qlik",Sender:"mehmet"),folder));
        Assert.Contains("No matching",WhatsAppExports.Search(new("qlik","bütçe"),folder));
    }

    [Fact]
    public void KeepsNewestMatchesAndNeverRepeatsMessages()
    {
        Save("Uzun.txt",string.Join('\n',Enumerable.Range(0,300).Select(i=>$"01.02.2025 {i/60:00}:{i%60:00} - A: {(i%4==0?"konu":"ara")} n{i}.")));
        var r=WhatsAppExports.Search(new("uzun","konu",Context:3,Max:10),folder);
        Assert.Contains("75 matches; only the newest 10",r);
        Assert.Contains("konu n296.",r);Assert.DoesNotContain("> 2025-02-01 04:16",r);
        var lines=r.Split('\n').Where(l=>l.Contains(" A: ")).ToList();
        Assert.Equal(lines.Count,lines.Distinct().Count());
        Assert.Equal(10,lines.Count(l=>l.StartsWith('>')));
    }

    [Fact]
    public void LimitsOutputSize()
    {
        Save("Buyuk.txt",string.Join('\n',Enumerable.Range(0,200).Select(i=>$"01.02.2025 {i/60:00}:{i%60:00} - A: konu {i} {new string('x',3000)}")));
        var r=WhatsAppExports.Search(new("buyuk","konu",Max:500),folder);
        Assert.InRange(r.Length,20_000,41_000);
        Assert.Contains("konu 199 ",r);
        Assert.Contains($"newest {r.Split('\n').Count(l=>l.StartsWith('>'))} are shown",r);
    }

    [Fact]
    public void ReadsChatFromZip()
    {
        using(var zip=ZipFile.Open(Path.Combine(folder,"WhatsApp Chat - Qlik.zip"),ZipArchiveMode.Create))
            foreach(var (n,t) in new[]{("a-notes.txt","yetki"),("_chat.txt","[06.01.2025 10:15:00] Ali: yetki ver")}){using var w=new StreamWriter(zip.CreateEntry(n).Open());w.Write(t);}
        Assert.Contains("Ali: yetki ver",WhatsAppExports.Search(new("Qlik","yetki"),folder));
        Assert.Contains("WhatsApp Chat - Qlik  (1 messages",WhatsAppExports.List(folder));
    }

    [Fact]
    public void ExplainsWhatIsMissing()
    {
        Assert.Contains(folder,WhatsAppExports.List(folder));
        Assert.Contains(folder,Assert.Throws<FileNotFoundException>(()=>WhatsAppExports.Search(new("Qlik","x"),folder)).Message);
        Save("Qlik A.txt",Android);Save("Qlik B.txt",Android);
        Assert.Contains("'Qlik B'",Assert.Throws<ArgumentException>(()=>WhatsAppExports.Search(new("Qlik","x"),folder)).Message);
        Assert.Contains("'Qlik A'",Assert.Throws<FileNotFoundException>(()=>WhatsAppExports.Search(new(@"..\x","x"),folder)).Message);
        Assert.Throws<ArgumentException>(()=>WhatsAppExports.Search(new("Qlik A"),folder));
    }
}
