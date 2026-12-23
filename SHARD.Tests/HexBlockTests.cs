using SHARD.Controls;

namespace SHARD.Tests;

public class HexBlockTests
{
    [Fact]
    public void New_IsEmpty()
    {
        var block = new HexBlock();
        Assert.True(block.IsEmpty);
        Assert.False(block.IsComplete);
        Assert.Null(block.Pending);
    }

    [Fact]
    public void StartOnly_IsPendingStart()
    {
        var block = new HexBlock();
        block.SetStart(100);
        Assert.False(block.IsEmpty);
        Assert.False(block.IsComplete);
        Assert.Equal(100, block.Pending);
        Assert.True(block.PendingIsStart);
    }

    [Fact]
    public void EndOnly_IsPendingEnd()
    {
        var block = new HexBlock();
        block.SetEnd(200);
        Assert.Equal(200, block.Pending);
        Assert.False(block.PendingIsStart);
    }

    [Theory]
    [InlineData(true)]    // start first
    [InlineData(false)]   // end first
    public void BothEnds_InEitherOrder_Complete(bool startFirst)
    {
        var block = new HexBlock();
        if (startFirst) { block.SetStart(16); block.SetEnd(300); }
        else            { block.SetEnd(300);  block.SetStart(16); }

        Assert.True(block.IsComplete);
        Assert.Null(block.Pending);
        Assert.Equal((16, 300), (block.Start, block.End));
    }

    [Fact]
    public void EndBeforeStart_IsSwapped()
    {
        var block = new HexBlock();
        block.SetStart(300);
        block.SetEnd(16);
        Assert.Equal((16, 300), (block.Start, block.End));
    }

    [Fact]
    public void StartAfterEnd_IsSwapped()
    {
        var block = new HexBlock();
        block.SetEnd(16);
        block.SetStart(300);
        Assert.Equal((16, 300), (block.Start, block.End));
    }

    [Fact]
    public void SameByte_IsAOneByteBlock()
    {
        var block = new HexBlock();
        block.SetStart(42);
        block.SetEnd(42);
        Assert.Equal((42, 42), (block.Start, block.End));
    }

    [Fact]
    public void SettingAnEndAgain_AdjustsTheBlock()
    {
        var block = new HexBlock();
        block.SetStart(100);
        block.SetEnd(200);

        block.SetEnd(250);
        Assert.Equal((100, 250), (block.Start, block.End));

        block.SetStart(50);
        Assert.Equal((50, 250), (block.Start, block.End));
    }

    [Fact]
    public void SettingAnEndAgain_AfterASwap_MovesThatSideOfTheBlock()
    {
        var block = new HexBlock();
        block.SetStart(300);
        block.SetEnd(16);      // swapped to 16-300

        block.SetEnd(400);     // the end is now 300, so it moves to 400
        Assert.Equal((16, 400), (block.Start, block.End));
    }

    [Fact]
    public void SettingTheEndAgain_PastTheStart_Swaps()
    {
        var block = new HexBlock();
        block.SetStart(100);
        block.SetEnd(200);

        block.SetEnd(10);
        Assert.Equal((10, 100), (block.Start, block.End));
    }

    [Fact]
    public void Clear_EmptiesTheBlock()
    {
        var block = new HexBlock();
        block.SetStart(1);
        block.SetEnd(2);
        block.Clear();
        Assert.True(block.IsEmpty);
        Assert.Null(block.Start);
        Assert.Null(block.End);
    }
}
