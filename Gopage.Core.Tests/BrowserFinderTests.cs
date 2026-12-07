using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class BrowserFinderTests
{
    [Fact]
    public void ExplicitExecutableOverrideIsReturnedAsFullPath()
    {
        var file=Path.GetTempFileName();
        try
        {
            var actual=new BrowserFinder().Find(BrowserKind.Chrome,file);
            Assert.Equal(Path.GetFullPath(file),actual);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void MissingOverrideFailsWithUsefulPath()
    {
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        var ex=Assert.Throws<FileNotFoundException>(()=>new BrowserFinder().Find(BrowserKind.Edge,path));
        Assert.Equal(path,ex.FileName);
    }
}
