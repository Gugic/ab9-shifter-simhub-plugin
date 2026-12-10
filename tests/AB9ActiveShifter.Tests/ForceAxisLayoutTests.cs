using System;
using AB9ActiveShifter.Core;
using Xunit;

namespace AB9ActiveShifter.Tests
{
    public class ForceAxisLayoutTests
    {
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 4)]
        public void NativeWindowsKeepsTheExistingSingleAxisLayout(bool yAxis, int offset)
        {
            var layout = new ForceAxisLayout(false, yAxis);
            Assert.Equal(new[] { offset }, layout.Axes);
            Assert.Equal(new[] { 1 }, layout.Directions);
            Assert.Equal(0, layout.ConditionIndex);
        }

        // Independent downstream model of Wine 11.17's Cartesian -> spherical -> PID
        // polar conversion and evdev's fixed physical X/Y plane. With one axis Wine sets
        // the spherical angle to zero regardless of whether rgdwAxes contains X or Y.
        private static (double X, double Y) ThroughWine(ForceAxisLayout layout, int magnitude)
        {
            double spherical = layout.Directions.Length == 1 ? 0
                : Math.Atan2(layout.Directions[1], layout.Directions[0]);
            double polar = spherical + Math.PI / 2;
            return (magnitude * Math.Sin(polar), -magnitude * Math.Cos(polar));
        }

        [Theory]
        [InlineData(false, -10000)]
        [InlineData(false, -2000)]
        [InlineData(false, 0)]
        [InlineData(false, 2000)]
        [InlineData(false, 10000)]
        [InlineData(true, -10000)]
        [InlineData(true, -2000)]
        [InlineData(true, 0)]
        [InlineData(true, 2000)]
        [InlineData(true, 10000)]
        public void WineKeepsSignedConstantForceOnTheRequestedPhysicalAxis(bool yAxis, int magnitude)
        {
            var layout = new ForceAxisLayout(true, yAxis);
            var actual = ThroughWine(layout, magnitude);
            Assert.Equal(new[] { 0, 4 }, layout.Axes);
            Assert.Equal(yAxis ? 0.0 : magnitude, actual.X, 6);
            Assert.Equal(yAxis ? magnitude : 0.0, actual.Y, 6);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WineConditionSlotsDoNotLeakOffsetCoefficientsOrSaturationToTheOtherAxis(bool yAxis)
        {
            var preset = new SpringPreset
            {
                Offset = -2345,
                PositiveCoefficient = 1234,
                NegativeCoefficient = -5678,
                PositiveSaturation = 321,
                NegativeSaturation = 765,
                DeadBand = 17
            };
            var layout = new ForceAxisLayout(true, yAxis);
            var physicalSlots = new SpringPreset[layout.Axes.Length];
            physicalSlots[layout.ConditionIndex] = preset;
            Assert.Equal(preset, physicalSlots[yAxis ? 1 : 0]);
            Assert.Equal(default(SpringPreset), physicalSlots[yAxis ? 0 : 1]);
        }

        private static double ConditionForce(SpringPreset preset, int position)
        {
            double delta = GateGeometry.AxisToDi(position) - preset.Offset;
            int coefficient = delta >= 0 ? preset.PositiveCoefficient : preset.NegativeCoefficient;
            double saturation = delta >= 0 ? preset.PositiveSaturation : preset.NegativeSaturation;
            return Math.Max(-saturation, Math.Min(saturation, -delta * coefficient / 10000.0));
        }

        private static (CalibrationResult Result, int MaxXDeflection, int Y) RunProbe(CalibrationTarget target, bool paired)
        {
            var layoutX = new ForceAxisLayout(paired, false);
            var layoutY = new ForceAxisLayout(paired, true);
            var probe = new PolarityCalibrator(target, 1000);
            int x = GateGeometry.AxisCenter, y = GateGeometry.AxisCenter;
            int maxXDeflection = 0;
            bool yTarget = target == CalibrationTarget.ConstantY || target == CalibrationTarget.SpringY;
            for (long now = 0; now < 6000 && !probe.IsComplete; now++)
            {
                ForceFrame frame = probe.Step(x, y, now);
                var pushX = ThroughWine(layoutX, frame.ConstantX);
                var pushY = ThroughWine(layoutY, frame.ConstantY);
                var conditionX = new SpringPreset[2];
                var conditionY = new SpringPreset[2];
                conditionX[layoutX.ConditionIndex] = frame.SpringX;
                conditionY[layoutY.ConditionIndex] = frame.SpringY;
                double forceX = pushX.X + pushY.X + ConditionForce(conditionX[0], x) + ConditionForce(conditionY[0], x);
                double forceY = pushX.Y + pushY.Y + ConditionForce(conditionX[1], y) + ConditionForce(conditionY[1], y);
                x = GateGeometry.Clamp(x + (int)Math.Round(forceX * 0.05), 0, 65535);
                y = GateGeometry.Clamp(y + (int)Math.Round(forceY * 0.05), 0, 65535);
                maxXDeflection = Math.Max(maxXDeflection, Math.Abs(x - GateGeometry.AxisCenter));
                if (paired) Assert.Equal(GateGeometry.AxisCenter, yTarget ? x : y);
            }
            Assert.True(probe.IsComplete);
            return (probe.Result, maxXDeflection, y);
        }

        [Theory]
        [InlineData(CalibrationTarget.ConstantY)]
        [InlineData(CalibrationTarget.SpringY)]
        public void LegacyOneAxisEffectsReproduceTheReportedYProbeMovingX(CalibrationTarget target)
        {
            var result = RunProbe(target, false);
            Assert.Equal(CalibrationOutcome.Inconclusive, result.Result.Outcome);
            Assert.Equal(0, result.Result.Score);
            Assert.Equal(GateGeometry.AxisCenter, result.Y);
            Assert.True(result.MaxXDeflection > 2000);
        }

        [Theory]
        [InlineData(CalibrationTarget.ConstantX)]
        [InlineData(CalibrationTarget.ConstantY)]
        [InlineData(CalibrationTarget.SpringX)]
        [InlineData(CalibrationTarget.SpringY)]
        public void ExplicitWineAxesLetAllFourProbeTargetsMeasureIndependently(CalibrationTarget target)
        {
            Assert.Equal(CalibrationOutcome.Correct, RunProbe(target, true).Result.Outcome);
        }
    }
}
