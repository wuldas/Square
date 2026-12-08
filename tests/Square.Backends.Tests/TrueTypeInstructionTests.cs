using System.Numerics;
using Square.ThirdParty.TrueType;
using Xunit;

namespace Square.Backends.Tests;

public sealed class TrueTypeInstructionTests
{
    [Theory]
    [InlineData(2.5f, 3f)]
    [InlineData(-2.5f, -3f)]
    [InlineData(2.496f, 3f)] // Already 2.5 in the instruction's 26.6 precision.
    [InlineData(-2.496f, -3f)]
    [InlineData(2.49f, 2f)]
    public void RoundToGridRoundsHalfPixelsAwayFromZero(float y, float expected)
    {
        var points = Fit([y], [0x00, 0xb0, 0, 0x2f]); // SVTCA[y], MDAP[round] point 0
        Assert.Equal(expected, points[0].Point.Y);
    }

    [Theory]
    [InlineData(0x49, 1f)]
    [InlineData(0x4a, 2f)]
    public void MeasureDistanceUsesCurrentOrOriginalPositions(byte measure, float expected)
    {
        // Set point 1 to y=1, measure from point 0, then store the measured distance in point 2.
        var points = Fit([0, 2, 0], [0x00, 0xb1, 1, 64, 0x48, 0xb2, 2, 1, 0, measure, 0x48]);
        Assert.Equal(expected, points[2].Point.Y);
    }

    [Theory]
    [InlineData(0x32)]
    [InlineData(0x33)]
    public void ShiftByReferenceMovesAnUntouchedPoint(byte shift)
    {
        var points = Fit([1.25f, 3.25f], [0x00, 0xb0, 0, 0x2f, 0xb0, 1, shift]);
        Assert.Equal(3f, points[1].Point.Y);
    }

    [Theory]
    [InlineData(317.625f, 93.375f, 1f)]
    [InlineData(-46.875f, -78.375f, -1f)]
    public void ReferenceShiftKeepsTheFoldOnTheCorrectSideOfTheHalfPixel(float reference, float fold, float expected)
    {
        // MDAP rounds the reference, SHP follows its displacement, then MDAP fits the fold.
        var points = Fit([reference / 64, fold / 64], [0x00, 0xb0, 0, 0x2f, 0xb0, 1, 0x33, 0xb0, 1, 0x2f]);
        Assert.Equal(expected, points[1].Point.Y);
    }

    [Fact]
    public void AHorizontalTouchDoesNotPreventVerticalInterpolation()
    {
        // Touch point 1 on X, round point 0 on Y, then interpolate Y over the contour.
        var points = Fit([1.25f, 3.25f], [0x01, 0xb0, 1, 0x2e, 0x00, 0xb0, 0, 0x2f, 0x30]);
        Assert.Equal(3f, points[1].Point.Y);
    }

    [Theory]
    [InlineData(0x30, 0x31)]
    [InlineData(0x31, 0x30)]
    public void LateAlignmentPreservesInterpolatedCurveHeights(byte firstAxis, byte secondAxis)
    {
        // Fit the baseline and interpolate the curve. A late monochrome ALIGNRP then
        // tries to flatten it by pulling both control points to that same height.
        var points = Fit([0.25f, 1.75f, 6.75f], [0x00, 0xb0, 0, 0x2f, firstAxis, secondAxis,
            0xb2, 1, 2, 2, 0x17, 0x3c]); // SLOOP 2, ALIGNRP
        Assert.Equal(0f, points[0].Point.Y);
        Assert.Equal(1.5f, points[1].Point.Y);
        Assert.Equal(6.5f, points[2].Point.Y);
    }

    [Fact]
    public void AlignmentsStillRunBetweenTheTwoIupAxes()
    {
        var points = Fit([1, 5], [0x00, 0x31, 0xb0, 1, 0x3c, 0x30]);
        Assert.Equal(1f, points[1].Point.Y);
    }

    [Theory]
    [InlineData(0x31, 0x30, 3f)]
    [InlineData(0x30, 0x31, 3.25f)]
    public void GrayscalePreservesCurvePointsAfterBothAxesAreInterpolated(byte firstIup, byte secondIup, float expectedY)
    {
        // Arial's D aligns curve points to a stem after IUP. Only the earlier stem rounding should move ink.
        var points = Fit([1.25f, 3.25f], [0x00, firstIup, 0xb0, 0, 0x2f, secondIup, 0xb0, 1, 0x3c]);
        Assert.Equal(1f, points[0].Point.Y);
        Assert.Equal(expectedY, points[1].Point.Y);
    }

    [Theory]
    [InlineData(0x36)]
    [InlineData(0x37)]
    public void ShiftZoneConsumesItsOperand(byte shift)
    {
        // Leave point 1 below the zone operand. DEPTH and SCFS write the final stack depth to it.
        var points = Fit([0, 0], [0x00, 0xb1, 1, 1, shift, 0x24, 0x48]);
        Assert.Equal(1f / 64, points[1].Point.Y);
    }

    [Theory]
    [InlineData(1, false, 40)]
    [InlineData(32, false, 0)]
    [InlineData(64, false, 1 << 13)]
    [InlineData(1024, false, 1 << 17)]
    [InlineData(2048, false, 0)]
    [InlineData(2048, true, 1 << 18)]
    [InlineData(4096, false, 1 << 19)]
    public void GetInfoReportsTheSelectedHintingAndMaskMode(int selector, bool symmetricSmoothing, int expected)
    {
        // SCFS writes the exact GETINFO result (in 26.6 units) into point zero.
        byte[] query = [0x00, 0xb0, 0, 0xb8, (byte)(selector >> 8), (byte)selector, 0x88, 0x48];
        Assert.Equal(expected / 64f, Fit([0], query, symmetricSmoothing)[0].Point.Y);
    }

    [Fact]
    public void FontCanOptOutOfBackwardCompatiblePointMovementForOneGlyph()
    {
        var vm = new TrueTypeInterpreter(16, 0, 0, 0, 0);
        vm.SetControlValueTable([], 1, 12, []);
        byte[] setX = [0x01, 0x30, 0x31, 0xb1, 0, 64, 0x48];
        byte[] optOut = [0xb1, 4, 3, 0x8e, .. setX];
        var native = new ControlPoint[5];
        Assert.True(vm.HintGlyph(native, [0], optOut, false, out _));
        Assert.Equal(1f, native[0].Point.X);
        var compatible = new ControlPoint[5];
        Assert.True(vm.HintGlyph(compatible, [0], setX, false, out _));
        Assert.Equal(0f, compatible[0].Point.X);
    }

    private static ControlPoint[] Fit(float[] heights, byte[] instructions, bool symmetricSmoothing = false)
    {
        var interpreter = new TrueTypeInterpreter(16, 0, 0, 0, 0, symmetricSmoothing);
        interpreter.InitializeFunctionDefs([]);
        interpreter.SetControlValueTable([], 1, 12, []);
        var points = new ControlPoint[heights.Length + 4];
        for (var i = 0; i < heights.Length; i++) points[i] = new ControlPoint(new Vector2(i, heights[i]), true);
        Assert.True(interpreter.HintGlyph(points, [(ushort)(heights.Length - 1)], instructions, isComposite: false, out _));
        return points;
    }
}
