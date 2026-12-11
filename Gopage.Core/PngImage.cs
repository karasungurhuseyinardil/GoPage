using System.Buffers.Binary;
using System.IO.Compression;

namespace Gopage.Core;

/// <summary>
/// Minimal RGBA bitmap that reads the 8-bit, non-interlaced PNGs Chromium produces and writes PNGs. Used to stitch
/// screenshot tiles together without an imaging library (keeps Native AOT builds dependency free).
/// </summary>
internal sealed class PngImage
{
    private static readonly byte[] Signature=[137,80,78,71,13,10,26,10];
    private static readonly uint[] CrcTable=BuildCrcTable();

    public int Width { get; }
    public int Height { get; }
    public byte[] Rgba { get; }

    public PngImage(int width,int height)
    {
        Width=width;Height=height;Rgba=new byte[checked(width*height*4)];
    }

    public static PngImage Decode(byte[] png)
    {
        if(png.Length<8||!png.AsSpan(0,8).SequenceEqual(Signature))throw new InvalidDataException("Not a PNG.");
        int width=0,height=0,colorType=0;
        using var idat=new MemoryStream();
        for(var pos=8;pos+8<=png.Length;)
        {
            var length=(int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
            var type=System.Text.Encoding.ASCII.GetString(png,pos+4,4);
            var data=png.AsSpan(pos+8,length);
            if(type=="IHDR")
            {
                width=(int)BinaryPrimitives.ReadUInt32BigEndian(data);
                height=(int)BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                colorType=data[9];
                if(data[8]!=8||data[12]!=0||colorType is not (2 or 6))
                    throw new InvalidDataException($"Unsupported PNG (bit depth {data[8]}, color type {colorType}, interlace {data[12]}).");
            }
            else if(type=="IDAT")idat.Write(data);
            else if(type=="IEND")break;
            pos+=12+length;
        }
        idat.Position=0;
        var bpp=colorType==6?4:3;
        var stride=width*bpp;
        var raw=new byte[(stride+1)*height];
        using(var z=new ZLibStream(idat,CompressionMode.Decompress))z.ReadExactly(raw);

        var image=new PngImage(width,height);
        var prev=new byte[stride];
        var cur=new byte[stride];
        for(var y=0;y<height;y++)
        {
            var filter=raw[y*(stride+1)];
            Array.Copy(raw,y*(stride+1)+1,cur,0,stride);
            for(var i=0;i<stride;i++)
            {
                int a=i>=bpp?cur[i-bpp]:0,b=prev[i],c=i>=bpp?prev[i-bpp]:0;
                cur[i]=(byte)(cur[i]+filter switch
                {
                    0=>0,
                    1=>a,
                    2=>b,
                    3=>(a+b)>>1,
                    4=>Paeth(a,b,c),
                    _=>throw new InvalidDataException($"Bad PNG filter {filter}.")
                });
            }
            var row=y*width*4;
            if(bpp==4)Array.Copy(cur,0,image.Rgba,row,stride);
            else for(var x=0;x<width;x++)
            {
                image.Rgba[row+x*4]=cur[x*3];image.Rgba[row+x*4+1]=cur[x*3+1];image.Rgba[row+x*4+2]=cur[x*3+2];image.Rgba[row+x*4+3]=255;
            }
            (prev,cur)=(cur,prev);
        }
        return image;
    }

    /// <summary>Copies <paramref name="source"/> into this image with its top-left corner at (x, y), clipped to bounds.</summary>
    public void Draw(PngImage source,int x,int y)
    {
        var w=Math.Min(source.Width,Width-x);
        if(w<=0||x<0)return;
        for(var row=0;row<source.Height;row++)
        {
            var ty=y+row;
            if(ty<0)continue;
            if(ty>=Height)break;
            Array.Copy(source.Rgba,row*source.Width*4,Rgba,(ty*Width+x)*4,w*4);
        }
    }

    /// <summary>A copy shrunk by an integer <paramref name="factor"/>, each pixel the average of a factor x factor block.</summary>
    public PngImage Downscale(int factor)
    {
        if(factor<=1)return this;
        var result=new PngImage(Math.Max(1,Width/factor),Math.Max(1,Height/factor));
        for(var y=0;y<result.Height;y++)
        for(var x=0;x<result.Width;x++)
        {
            int r=0,g=0,b=0,a=0;
            for(var dy=0;dy<factor;dy++)
            {
                var row=((y*factor+dy)*Width+x*factor)*4;
                for(var dx=0;dx<factor;dx++){r+=Rgba[row];g+=Rgba[row+1];b+=Rgba[row+2];a+=Rgba[row+3];row+=4;}
            }
            var n=factor*factor;var o=(y*result.Width+x)*4;
            result.Rgba[o]=(byte)(r/n);result.Rgba[o+1]=(byte)(g/n);result.Rgba[o+2]=(byte)(b/n);result.Rgba[o+3]=(byte)(a/n);
        }
        return result;
    }

    /// <summary>The top-left <paramref name="width"/> x <paramref name="height"/> pixels as a new image.</summary>
    public PngImage Crop(int width,int height)
    {
        if(width==Width&&height==Height)return this;
        var result=new PngImage(Math.Max(1,width),Math.Max(1,height));
        for(var y=0;y<result.Height&&y<Height;y++)Array.Copy(Rgba,y*Width*4,result.Rgba,y*result.Width*4,Math.Min(result.Width,Width)*4);
        return result;
    }

    public byte[] Encode()
    {
        var stride=Width*4;
        var raw=new byte[(stride+1)*Height];
        for(var y=0;y<Height;y++)
        {
            // "Up" filter: screenshots repeat a lot from one row to the next, so the differences compress far better.
            var o=y*(stride+1);
            raw[o]=y==0?(byte)0:(byte)2;
            for(var i=0;i<stride;i++)raw[o+1+i]=(byte)(Rgba[y*stride+i]-(y==0?0:Rgba[(y-1)*stride+i]));
        }
        using var compressed=new MemoryStream();
        using(var z=new ZLibStream(compressed,CompressionLevel.Optimal,leaveOpen:true))z.Write(raw);

        using var png=new MemoryStream();
        png.Write(Signature);
        var ihdr=new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr,(uint)Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4),(uint)Height);
        ihdr[8]=8;ihdr[9]=6;
        WriteChunk(png,"IHDR",ihdr);
        WriteChunk(png,"IDAT",compressed.ToArray());
        WriteChunk(png,"IEND",[]);
        return png.ToArray();
    }

    private static void WriteChunk(Stream s,string type,byte[] data)
    {
        Span<byte> head=stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(head,(uint)data.Length);
        System.Text.Encoding.ASCII.GetBytes(type,head[4..]);
        s.Write(head);
        s.Write(data);
        var crc=Crc(Crc(0xFFFFFFFFu,head[4..]),data)^0xFFFFFFFFu;
        Span<byte> tail=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail,crc);
        s.Write(tail);
    }

    private static uint Crc(uint crc,ReadOnlySpan<byte> data)
    {
        foreach(var b in data)crc=CrcTable[(crc^b)&0xFF]^(crc>>8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table=new uint[256];
        for(uint n=0;n<256;n++)
        {
            var c=n;
            for(var k=0;k<8;k++)c=(c&1)!=0?0xEDB88320u^(c>>1):c>>1;
            table[n]=c;
        }
        return table;
    }

    private static int Paeth(int a,int b,int c)
    {
        int p=a+b-c,pa=Math.Abs(p-a),pb=Math.Abs(p-b),pc=Math.Abs(p-c);
        return pa<=pb&&pa<=pc?a:pb<=pc?b:c;
    }
}
