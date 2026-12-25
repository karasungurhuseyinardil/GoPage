using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class WhatsAppLauncherTests
{
    [Theory]
    [InlineData(null,null,"whatsapp://")]
    [InlineData(" ","","whatsapp://")]
    [InlineData("+1 (202) 555-0100",null,"whatsapp://send?phone=12025550100")]
    [InlineData("0012025550100",null,"whatsapp://send?phone=12025550100")]
    [InlineData(null,"Selam kuzen, nasılsın?","whatsapp://send?text=Selam%20kuzen%2C%20nas%C4%B1ls%C4%B1n%3F")]
    [InlineData("12025550100","a&phone=999#x\n\"b\"","whatsapp://send?phone=12025550100&text=a%26phone%3D999%23x%0A%22b%22")]
    public void BuildsLink(string? phone,string? text,string expected)=>Assert.Equal(expected,WhatsAppLauncher.BuildLink(phone,text));

    [Theory]
    [InlineData("0532 000 00 00")]
    [InlineData("12345")]
    [InlineData("1234567890123456")]
    [InlineData("+")]
    [InlineData("12025550100&text=hi")]
    [InlineData("1202+5550100")]
    [InlineData("call me")]
    public void RejectsBadPhone(string phone)=>Assert.Throws<ArgumentException>(()=>WhatsAppLauncher.BuildLink(phone));

    [Fact]
    public void RejectsTooLongMessage()=>Assert.Throws<ArgumentException>(()=>WhatsAppLauncher.BuildLink(null,new string('a',WhatsAppLauncher.MaxLinkLength)));
}
