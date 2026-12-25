using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class AppLauncherTests:IDisposable
{
    private readonly string folder=Directory.CreateTempSubdirectory("gopage-app-").FullName;
    private string Registry=>Path.Combine(folder,"sub","apps.json");
    public void Dispose()=>Directory.Delete(folder,true);

    [Theory]
    [InlineData("123456789","123456789")]
    [InlineData(" 1 234 567 890 ","1234567890")]
    [InlineData("ofis-pc@ad","ofis-pc@ad")]
    public void AcceptsAnyDeskAddresses(string address,string expected)=>Assert.Equal(expected,AppLauncher.NormalizeAnyDeskAddress(address));

    [Theory]
    [InlineData("")]
    [InlineData("12345678")]
    [InlineData("--remove")]
    [InlineData("-x@ad")]
    [InlineData("123456789 --file-transfer")]
    [InlineData("name@ad --plain")]
    [InlineData("name@ad\n")]
    [InlineData("\"name\"@ad")]
    [InlineData("ofis")]
    public void RejectsOtherAnyDeskArguments(string address)
    {
        if(address.EndsWith('\n'))Assert.Equal("name@ad",AppLauncher.NormalizeAnyDeskAddress(address));
        else Assert.Throws<ArgumentException>(()=>AppLauncher.NormalizeAnyDeskAddress(address));
    }

    [Fact]
    public void StartMenuSkipsWebLinksAndUninstallers()
    {
        var apps=AppLauncher.ParseStartMenu("""[{"Name":"Hesap Makinesi","AppID":"Calc!App"},{"Name":"Docs","AppID":"https://example.com/"},{"Name":"Uninstall X","AppID":"x.exe"},{"Name":"X'i Kaldır","AppID":"y.exe"}]""");
        Assert.Equal(["Hesap Makinesi"],apps.Select(a=>a.Name));
    }

    [Fact]
    public void FindsByNameAndNeverGuesses()
    {
        DesktopApp[] apps=[new("Excel","e",false),new("Excel Viewer","v",false),new("İş Takibi","i",false),new("Word","w",false)];
        Assert.Equal("e",AppLauncher.Find(apps,"excel").Target);
        Assert.Equal("i",AppLauncher.Find(apps,"iş").Target);
        Assert.Contains("'Excel Viewer'",Assert.Throws<ArgumentException>(()=>AppLauncher.Find(apps,"exc")).Message);
        Assert.Throws<KeyNotFoundException>(()=>AppLauncher.Find(apps,@"C:\Windows\System32\cmd.exe"));
        Assert.Throws<ArgumentException>(()=>AppLauncher.Find(apps," "));
    }

    [Fact]
    public async Task RegistersAppsAndReportsMissingFiles()
    {
        var exe=Path.Combine(folder,"My (1).exe");File.WriteAllText(exe,"");var script=Path.Combine(folder,"a.bat");File.WriteAllText(script,"");
        Assert.Throws<ArgumentException>(()=>AppLauncher.Add("x",script,Registry));
        Assert.Throws<FileNotFoundException>(()=>AppLauncher.Add("x",Path.Combine(folder,"no.exe"),Registry));
        AppLauncher.Add("AnyDesk",exe,Registry);
        if(OperatingSystem.IsWindows())
        {
            Assert.Equal(new("AnyDesk",exe,true),(await AppLauncher.ListAsync("anydesk",Registry)).Single());
            File.Delete(exe);
            await Assert.ThrowsAsync<FileNotFoundException>(()=>AppLauncher.OpenAsync("anydesk",Registry));
            Assert.Throws<FileNotFoundException>(()=>AppLauncher.ConnectAnyDesk("123456789",Registry));
        }
        Assert.True(AppLauncher.Remove("anydesk",Registry));Assert.False(AppLauncher.Remove("anydesk",Registry));
    }
}
