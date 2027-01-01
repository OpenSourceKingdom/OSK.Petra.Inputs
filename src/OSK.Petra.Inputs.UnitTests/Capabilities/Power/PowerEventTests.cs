using OSK.Petra.Inputs.Capabilities.Power;

namespace OSK.Petra.Inputs.UnitTests.Capabilities.Power;

public class PowerEventTests
{
    #region Activate

    [Theory]
    [InlineData(-2f, -1f)]
    [InlineData(-0.5f, -0.5f)]
    [InlineData(0.5f, 0.5f)]
    [InlineData(2f, 1f)]
    public void Activate_DirectionalAxis_LimitsPowerToNegativeOneToOne(float power, float expectedPower)
    {
        // Arrange

        // Act
        var result = PowerEvent.Activate(PowerAxis.X, power);

        // Assert
        Assert.Equal(expectedPower, result.Power);
    }

    [Theory]
    [InlineData(-0.5f, 0f)]
    [InlineData(0.5f, 0.5f)]
    [InlineData(2f, 1f)]
    public void Activate_NeutralAxis_LimitsPowerToZeroToOne(float power, float expectedPower)
    {
        // Arrange

        // Act
        var result = PowerEvent.Activate(power);

        // Assert
        Assert.Equal(expectedPower, result.Power);
    }

    #endregion
}