using SHARD.Controls;

namespace SHARD.Tests;

public class HexLayoutTests
{
    // 40 bytes: two full rows of 16 and a short last row of 8 (offsets 32-39).
    private const int Length = 40;

    // Middle of byte i's hex pair / text character, in character columns.
    private static double HexX(int i)  => HexLayout.ColHex + i * 3 + (i >= 8 ? 1 : 0) + 0.5;
    private static double TextX(int i) => HexLayout.ColAscii + i + 0.5;

    // ── HitTest: what a click lands on ───────────────────────────────────────

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(7, 0, 7)]
    [InlineData(8, 0, 8)]     // first byte of the second group of 8
    [InlineData(15, 1, 31)]
    [InlineData(3, 2, 35)]
    public void HitTest_HexColumn(int byteInRow, int row, int expected)
    {
        Assert.Equal(expected, HexLayout.HitTest(HexX(byteInRow), row + 0.5, Length, out var column));
        Assert.Equal(HexColumn.Hex, column);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(15, 0, 15)]
    [InlineData(4, 1, 20)]
    public void HitTest_TextColumn(int byteInRow, int row, int expected)
    {
        Assert.Equal(expected, HexLayout.HitTest(TextX(byteInRow), row + 0.5, Length, out var column));
        Assert.Equal(HexColumn.Text, column);
    }

    [Fact]
    public void HitTest_OutsideTheColumnsOrData_IsMiss()
    {
        Assert.Equal(-1, HexLayout.HitTest(2, 0.5, Length, out _));                              // offset column
        Assert.Equal(-1, HexLayout.HitTest(HexLayout.ColSep + 0.5, 0.5, Length, out _));         // separator
        Assert.Equal(-1, HexLayout.HitTest(HexLayout.ColAscii + 16.5, 0.5, Length, out _));      // right of the text
        Assert.Equal(-1, HexLayout.HitTest(HexX(0), -0.5, Length, out _));                       // above
        Assert.Equal(-1, HexLayout.HitTest(HexX(0), 3.5, Length, out _));                        // below
        Assert.Equal(-1, HexLayout.HitTest(HexX(0), 0.5, 0, out _));                             // no data
    }

    [Fact]
    public void HitTest_PastTheEndOfAShortLastRow_GivesItsLastByte()
    {
        Assert.Equal(39, HexLayout.HitTest(HexX(12), 2.5, Length, out _));
        Assert.Equal(39, HexLayout.HitTest(TextX(12), 2.5, Length, out _));
    }

    // ── NearestByte: where a drag has got to ─────────────────────────────────

    [Theory]
    [InlineData(HexColumn.Hex)]
    [InlineData(HexColumn.Text)]
    public void NearestByte_InsideTheColumn_MatchesHitTest(HexColumn column)
    {
        double x = column == HexColumn.Hex ? HexX(5) : TextX(5);
        Assert.Equal(21, HexLayout.NearestByte(x, 1.5, Length, column));
    }

    [Fact]
    public void NearestByte_HexDrag_LeftOfTheColumn_GivesRowStart_AndRightGivesRowEnd()
    {
        Assert.Equal(16, HexLayout.NearestByte(1, 1.5, Length, HexColumn.Hex));                      // offset column
        Assert.Equal(31, HexLayout.NearestByte(HexLayout.ColSep + 0.5, 1.5, Length, HexColumn.Hex));  // separator
        Assert.Equal(31, HexLayout.NearestByte(TextX(2), 1.5, Length, HexColumn.Hex));               // over the text column
        Assert.Equal(31, HexLayout.NearestByte(200, 1.5, Length, HexColumn.Hex));                    // beyond the control
        Assert.Equal(16, HexLayout.NearestByte(-50, 1.5, Length, HexColumn.Hex));
    }

    [Fact]
    public void NearestByte_TextDrag_LeftOfTheColumn_GivesRowStart_AndRightGivesRowEnd()
    {
        Assert.Equal(16, HexLayout.NearestByte(HexX(10), 1.5, Length, HexColumn.Text));              // over the hex column
        Assert.Equal(16, HexLayout.NearestByte(HexLayout.ColSep + 0.5, 1.5, Length, HexColumn.Text));
        Assert.Equal(31, HexLayout.NearestByte(HexLayout.ColAscii + 16.5, 1.5, Length, HexColumn.Text));
    }

    [Theory]
    [InlineData(HexColumn.Hex)]
    [InlineData(HexColumn.Text)]
    public void NearestByte_AboveTheData_GivesFirstByte_AndBelowGivesLast(HexColumn column)
    {
        Assert.Equal(0,  HexLayout.NearestByte(HexX(9), -0.1, Length, column));
        Assert.Equal(0,  HexLayout.NearestByte(HexX(9), -40, Length, column));
        Assert.Equal(39, HexLayout.NearestByte(HexX(0), 3.0, Length, column));
        Assert.Equal(39, HexLayout.NearestByte(HexX(0), 99, Length, column));
    }

    [Theory]
    [InlineData(HexColumn.Hex)]
    [InlineData(HexColumn.Text)]
    public void NearestByte_ShortLastRow_PastItsEnd_GivesLastByte(HexColumn column)
    {
        double inColumn = column == HexColumn.Hex ? HexX(14) : TextX(14);
        Assert.Equal(39, HexLayout.NearestByte(inColumn, 2.5, Length, column));
        Assert.Equal(39, HexLayout.NearestByte(200, 2.5, Length, column));
        Assert.Equal(32, HexLayout.NearestByte(-1, 2.5, Length, column));
    }

    [Fact]
    public void NearestByte_NoData_IsMiss() =>
        Assert.Equal(-1, HexLayout.NearestByte(HexX(0), 0.5, 0, HexColumn.Hex));

    // Selections across rows, as a drag from a pressed byte to a pointer position: forward and
    // backward, starting in each column, and ending on the short last row.

    [Theory]
    [InlineData(HexColumn.Hex,  3,  0, 200.0, 2.5, 3, 39)]    // forward to past the end of the short last row
    [InlineData(HexColumn.Text, 3,  0, 200.0, 2.5, 3, 39)]
    [InlineData(HexColumn.Hex,  35, 2, -5.0, 0.5, 0, 35)]     // backward to left of the first row
    [InlineData(HexColumn.Text, 35, 2, -5.0, 0.5, 0, 35)]
    [InlineData(HexColumn.Hex,  20, 1, -5.0, -3.0, 0, 20)]    // backward to above the data
    [InlineData(HexColumn.Text, 20, 1, 200.0, 9.0, 20, 39)]   // forward to below the data
    public void DragAcrossRows_SelectsTheExpectedRange(
        HexColumn column, int pressed, int pressedRow, double toX, double toRow, int lo, int hi)
    {
        double pressX = column == HexColumn.Hex ? HexX(pressed % 16) : TextX(pressed % 16);
        int anchor = HexLayout.HitTest(pressX, pressedRow + 0.5, Length, out var pressedColumn);
        Assert.Equal(pressed, anchor);
        Assert.Equal(column, pressedColumn);

        int end = HexLayout.NearestByte(toX, toRow, Length, pressedColumn);
        Assert.Equal((lo, hi), (Math.Min(anchor, end), Math.Max(anchor, end)));
    }

    // ── Formatting for copy ──────────────────────────────────────────────────

    [Fact]
    public void FormatHex_IsSpaceSeparatedPairs()
    {
        Assert.Equal("53 51 4C 00 FF", HexLayout.FormatHex([0x53, 0x51, 0x4C, 0x00, 0xFF]));
        Assert.Equal("", HexLayout.FormatHex([]));
    }

    [Fact]
    public void FormatText_ShowsPrintableAscii_AndDotsForTheRest()
    {
        Assert.Equal("SQL.~..", HexLayout.FormatText([0x53, 0x51, 0x4C, 0x00, 0x7E, 0x7F, 0x0A]));
    }

    [Fact]
    public void FormatText_SpanningRows_HasNoLineBreaks()
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes("SQLite format 3\0and a second row");
        Assert.Equal("SQLite format 3.and a second row", HexLayout.FormatText(bytes));
    }
}
