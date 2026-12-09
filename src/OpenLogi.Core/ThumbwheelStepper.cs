namespace OpenLogi.Core;

/// <summary>
/// Turns diverted thumb wheel rotation (ThumbWheel 0x2150 events) into discrete
/// binding steps: one step per <c>divertedResolution / nativeResolution</c>
/// increments, i.e. as many steps per revolution as the wheel produces scroll
/// steps natively. Rotation short of a step carries over between calls.
/// </summary>
public sealed class ThumbwheelStepper
{
    private readonly int _countsPerStep;
    private int _carry;

    public ThumbwheelStepper(int nativeResolution, int divertedResolution)
    {
        if (nativeResolution <= 0) throw new ArgumentOutOfRangeException(nameof(nativeResolution));
        if (divertedResolution <= 0) throw new ArgumentOutOfRangeException(nameof(divertedResolution));
        _countsPerStep = Math.Max(1, divertedResolution / nativeResolution);
    }

    /// <summary>Rotation increments that make one step.</summary>
    public int CountsPerStep => _countsPerStep;

    /// <summary>Add a rotation increment; returns the signed number of whole steps completed (0 = none yet).</summary>
    public int Add(int rotation)
    {
        // A reversal starts from zero: leftover travel one way must not delay the other.
        if (rotation != 0 && _carry != 0 && Math.Sign(rotation) != Math.Sign(_carry)) _carry = 0;
        _carry += rotation;
        var steps = _carry / _countsPerStep;
        _carry -= steps * _countsPerStep;
        return steps;
    }

    /// <summary>Drop any partial step (a new turn begins).</summary>
    public void Reset() => _carry = 0;
}
