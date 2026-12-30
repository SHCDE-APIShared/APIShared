using APIShared.Simulation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace APIShared.Tests;

[TestClass]
public sealed class SimulationPhaseTests
{
    [TestMethod]
    public void EveryPhaseSurvivesWithIndependentSelectors()
    {
        for (int phase = 0; phase < 200; ++phase)
        {
            var original = new SimulationPhaseSnapshot(11, 13016, phase, 100, 287, 1072);
            var bytes = original.Encode();
            Assert.AreEqual(20, bytes.Length);
            var loaded = SimulationPhaseSnapshot.Decode(12, bytes);
            Assert.AreEqual(phase, loaded.Position);
            Assert.IsFalse(loaded.Matches(original));
            Assert.IsTrue(loaded.Matches(new SimulationPhaseSnapshot(12, 13016, 0, 100, 287, 1072)));
        }
    }

    [TestMethod]
    public void OnlyTheMissingPhaseMayDiffer()
    {
        var save = new SimulationPhaseSnapshot(2, 13016, 15, 15, 15, 215);
        Assert.IsTrue(save.Matches(new SimulationPhaseSnapshot(2, 13016, 0, 15, 15, 215)));
        Assert.IsFalse(save.Matches(new SimulationPhaseSnapshot(2, 13017, 0, 15, 15, 215)));
        Assert.IsFalse(save.Matches(new SimulationPhaseSnapshot(2, 13016, 0, 16, 15, 215)));
        Assert.IsFalse(save.Matches(new SimulationPhaseSnapshot(2, 13016, 0, 15, 16, 215)));
        Assert.IsFalse(save.Matches(new SimulationPhaseSnapshot(2, 13016, 0, 15, 15, 216)));
    }

    [TestMethod]
    public void RejectsWrongSizeAndOutOfRangePosition()
    {
        foreach (int length in new[] { 0, 19, 21 })
            Assert.ThrowsExactly<InvalidDataException>(() => SimulationPhaseSnapshot.Decode(1, new byte[length]));
        var bytes = new byte[20];
        foreach (int phase in new[] { -1, 200, int.MaxValue })
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), phase);
            Assert.ThrowsExactly<InvalidDataException>(() => SimulationPhaseSnapshot.Decode(1, bytes));
        }
    }
}
