using MijnThuis.Worker.Helpers;
using Shouldly;

namespace MijnThuis.Tests.Solar;

public class AnkerEnergyAccumulatorTests
{
    private static readonly DateTime Start = new(2026, 12, 8, 10, 0, 0);

    [Fact]
    public void ChargingAndDischargingAreSplitOverQuarterHourSlots()
    {
        var accumulator = new AnkerEnergyAccumulator();

        accumulator.AddSample(Start.AddMinutes(14), 1200M);
        accumulator.AddSample(Start.AddMinutes(15), -600M).ShouldHaveSingleItem().ChargeEnergy.ShouldBe(20M);
        accumulator.AddSample(Start.AddMinutes(16), 0M);
        var completed = accumulator.AddSample(Start.AddMinutes(30), 0M);

        var slot = completed.ShouldHaveSingleItem();
        slot.Date.ShouldBe(Start.AddMinutes(15));
        slot.ChargeEnergy.ShouldBe(0M);
        slot.DischargeEnergy.ShouldBe(10M);
    }

    [Fact]
    public void GapsLongerThanFiveMinutesAreNotCounted()
    {
        var accumulator = new AnkerEnergyAccumulator();

        accumulator.AddSample(Start, 3000M);
        var completed = accumulator.AddSample(Start.AddMinutes(20), 0M);

        completed.ShouldBeEmpty();
    }
}
