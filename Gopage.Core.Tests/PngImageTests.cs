using System.IO.Compression;
using Gopage.Core;

namespace Gopage.Core.Tests;

public sealed class PngImageTests
{
    private static PngImage Gradient(int width,int height)
    {
        var image=new PngImage(width,height);
        for(var y=0;y<height;y++)
        for(var x=0;x<width;x++)
        {
            var o=(y*width+x)*4;
            image.Rgba[o]=(byte)x;image.Rgba[o+1]=(byte)y;image.Rgba[o+2]=(byte)(x^y);image.Rgba[o+3]=255;
        }
        return image;
    }

    [Fact]
    public void EncodeThenDecodeKeepsEveryPixel()
    {
        var image=Gradient(97,61);
        var back=PngImage.Decode(image.Encode());
        Assert.Equal(97,back.Width);
        Assert.Equal(61,back.Height);
        Assert.Equal(image.Rgba,back.Rgba);
    }

    [Fact]
    public void DecodesRgbPngsWithEveryFilterType()
    {
        // Hand-built 3x5 RGB PNG whose rows use filters None, Sub, Up, Average and Paeth.
        const int w=3,h=5;
        var pixels=new byte[h,w*3];
        for(var y=0;y<h;y++)for(var i=0;i<w*3;i++)pixels[y,i]=(byte)(y*40+i*17);
        var raw=new List<byte>();
        for(var y=0;y<h;y++)
        {
            raw.Add((byte)y);
            for(var i=0;i<w*3;i++)
            {
                int a=i>=3?pixels[y,i-3]:0,b=y>0?pixels[y-1,i]:0,c=i>=3&&y>0?pixels[y-1,i-3]:0;
                int p=a+b-c,pa=Math.Abs(p-a),pb=Math.Abs(p-b),pc=Math.Abs(p-c);
                var predictor=y switch{0=>0,1=>a,2=>b,3=>(a+b)>>1,_=>pa<=pb&&pa<=pc?a:pb<=pc?b:c};
                raw.Add((byte)(pixels[y,i]-predictor));
            }
        }
        using var z=new MemoryStream();
        using(var zs=new ZLibStream(z,CompressionLevel.Optimal,leaveOpen:true))zs.Write(raw.ToArray());
        var png=BuildPng(w,h,colorType:2,z.ToArray());

        var image=PngImage.Decode(png);
        for(var y=0;y<h;y++)
        for(var x=0;x<w;x++)
        {
            var o=(y*w+x)*4;
            Assert.Equal(new[]{pixels[y,x*3],pixels[y,x*3+1],pixels[y,x*3+2],(byte)255},image.Rgba[o..(o+4)]);
        }
    }

    [Fact]
    public void DrawCropAndDownscale()
    {
        var canvas=new PngImage(10,10);
        var tile=Gradient(4,4);
        canvas.Draw(tile,8,8); // clipped to the 2x2 corner
        const int corner=(8*10+8)*4;
        Assert.Equal(tile.Rgba[0..4],canvas.Rgba[corner..(corner+4)]);
        Assert.Equal(new byte[4],canvas.Rgba[0..4]);

        var cropped=canvas.Crop(9,9);
        Assert.Equal((9,9),(cropped.Width,cropped.Height));

        var small=Gradient(8,6).Downscale(2);
        Assert.Equal((4,3),(small.Width,small.Height));
        // First pixel averages x 0..1 and y 0..1 of the red channel (x): (0+1+0+1)/4 = 0.
        Assert.Equal(0,small.Rgba[0]);
        Assert.Equal(2,small.Rgba[4]); // x 2..3 -> (2+3+2+3)/4
    }

    [Fact]
    public void FitForModelLeavesSmallImagesAndShrinksLargeOnes()
    {
        var small=Gradient(200,100).Encode();
        var kept=PageCapture.FitForModel(small);
        Assert.Equal(1,kept.Factor);
        Assert.Same(small,kept.Png);

        var tall=new PngImage(100,9000).Encode();
        var fit=PageCapture.FitForModel(tall);
        Assert.Equal(2,fit.Factor);
        Assert.Equal((50,4500),(fit.Width,fit.Height));
        var decoded=PngImage.Decode(fit.Png);
        Assert.Equal((50,4500),(decoded.Width,decoded.Height));
    }

    private static byte[] BuildPng(int width,int height,byte colorType,byte[] idat)
    {
        var ihdr=new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr,(uint)width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4),(uint)height);
        ihdr[8]=8;ihdr[9]=colorType;
        using var ms=new MemoryStream();
        ms.Write([137,80,78,71,13,10,26,10]);
        foreach(var (type,data) in new[]{("IHDR",ihdr),("IDAT",idat),("IEND",Array.Empty<byte>())})
        {
            var len=new byte[4];System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len,(uint)data.Length);
            ms.Write(len);ms.Write(System.Text.Encoding.ASCII.GetBytes(type));ms.Write(data);ms.Write(new byte[4]); // CRC is not checked
        }
        return ms.ToArray();
    }
}
