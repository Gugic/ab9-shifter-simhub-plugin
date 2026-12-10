namespace AB9ActiveShifter.Core
{
    /// <summary>
    /// DirectInput transport coordinates, not force arithmetic. Native Windows keeps its
    /// one-axis effects. Wine/evdev needs an explicit X/Y vector and fixed X/Y condition
    /// slots: a one-axis Y vector otherwise becomes the same polar direction as X.
    /// Offsets are those of the DIJOYSTATE X/Y fields, verified against SharpDX at build/probe time.
    /// </summary>
    public sealed class ForceAxisLayout
    {
        public readonly int[] Axes;
        public readonly int[] Directions;
        public readonly int ConditionIndex;

        public ForceAxisLayout(bool pairedAxes, bool yAxis)
        {
            Axes = pairedAxes ? new[] { 0, 4 } : new[] { yAxis ? 4 : 0 };
            Directions = pairedAxes ? new[] { yAxis ? 0 : 1, yAxis ? 1 : 0 } : new[] { 1 };
            ConditionIndex = pairedAxes && yAxis ? 1 : 0;
        }
    }
}
