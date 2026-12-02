namespace AnvilLOD.Core.Occlusion;

/// <summary>
/// A cell's MHDT as the plugin stores it, decoded: a base height (a multiple of 128 at or below the cell's lowest sample) and a
/// 32 x 32 grid of steps of 128 units above it, X major (<c>Steps[x * 32 + y]</c>, the order <see cref="OcclusionCalculator.BuildMaxHeight"/>
/// writes). <see cref="HeightAt"/> rounds every sample up to its step, which is the field the game itself has and the one every
/// Occlusion.esp already carries, so the false-hide test can walk the ground without a load order scan. The rounding can only raise
/// the ground, so it can only hide more, never manufacture a false hide.
/// </summary>
public sealed record MaxHeightData(float Offset, byte[] Steps)
{
    public const int Sides = 32;
    public const int ByteCount = Sides * Sides;

    public bool IsValid => Steps.Length == ByteCount;

    /// <summary>Height of the sample at (x, y) within the cell, in world units.</summary>
    public float HeightAt(int x, int y) => Offset + Steps[x * Sides + y] * OcclusionGrid.SampleSize;
}
