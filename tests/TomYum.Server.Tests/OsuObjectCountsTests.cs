using System.Text;

using TomYum.Performance;

using Xunit;

namespace TomYum.Server.Tests;

public sealed class OsuObjectCountsTests
{
    [Fact]
    public void HitObjects_AreCountedByType_ManiaHoldsAsSliders()
    {
        var osu = Encoding.UTF8.GetBytes("""
            osu file format v14

            [General]
            Mode: 0

            [HitObjects]
            256,192,1000,1,0,0:0:0:0:
            256,192,1500,5,0,0:0:0:0:
            100,100,2000,2,0,B|200:200,1,100
            256,192,3000,12,0,4000,0:0:0:0:
            64,192,5000,128,0,5500:0:0:0:0:
            // a comment
            """);
        Assert.Equal(new OsuObjectCounts(2, 2, 1), OsuObjectCounts.Read(osu));
        Assert.Null(OsuObjectCounts.Read(Encoding.UTF8.GetBytes("osu file format v14\n[HitObjects]\n")));
    }
}
