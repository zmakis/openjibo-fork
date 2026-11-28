using Jibo.Cloud.Application.Services;

namespace Jibo.Cloud.Tests.Application;

public sealed class HouseReportTests
{
    [Theory]
    [InlineData("house report", true)]
    [InlineData("give me the home status", true)]
    [InlineData("how's the house", true)]
    [InlineData("which lights are on", true)]
    [InlineData("are any lights still on", true)]
    [InlineData("turn on the kitchen lights", false)]
    [InlineData("turn the lights off", false)]
    public void IsHouseReportRequest_MatchesReportPhrases(string text, bool expected)
    {
        Assert.Equal(expected, JiboInteractionService.IsHouseReportRequest(text));
    }

    [Fact]
    public void ReadLights_CountsRealLightsAndSkipsGroupsAndUnavailable()
    {
        const string json = """
        [
          {"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen"}},
          {"entity_id":"light.porch","state":"on","attributes":{}},
          {"entity_id":"light.bedroom","state":"off","attributes":{"friendly_name":"Bedroom"}},
          {"entity_id":"light.garage","state":"unavailable","attributes":{"friendly_name":"Garage"}},
          {"entity_id":"light.downstairs","state":"on","attributes":{"friendly_name":"Downstairs","entity_id":["light.kitchen"]}},
          {"entity_id":"switch.fan","state":"on","attributes":{"friendly_name":"Fan"}}
        ]
        """;

        var (on, total) = JiboInteractionService.ReadLights(json);

        Assert.Equal(3, total);
        Assert.Equal(new[] { "Kitchen", "porch" }, on);
    }

    [Fact]
    public void Speech_And_Screen_DescribeLights()
    {
        var on = new[] { "Kitchen", "Living Room", "Porch" };
        Assert.Equal("3 of 12 lights are on: Kitchen, Living Room and Porch.",
            JiboInteractionService.BuildHouseReportSpeech(on, 12));
        Assert.Equal("All 12 lights in the house are off.", JiboInteractionService.BuildHouseReportSpeech([], 12));
        Assert.Equal("House\nLights on: 3 / 12\nKitchen\nLiving Room\nPorch",
            JiboInteractionService.BuildHouseReportScreen(on, 12));
    }

    [Fact]
    public void ReadTemperature_UsesThermostatCurrentAndTarget()
    {
        const string json = """
        [
          {"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen"}},
          {"entity_id":"climate.hallway","state":"heat","attributes":{"current_temperature":21.4,"temperature":22}},
          {"entity_id":"sensor.bedroom_temp","state":"19.0","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}}
        ]
        """;

        var temperature = JiboInteractionService.ReadTemperature(json);

        Assert.Equal(21.4, temperature.Inside);
        Assert.Equal(22, temperature.Target);
        Assert.Equal("It's 21 degrees inside, the thermostat is set to 22.",
            JiboInteractionService.BuildTemperatureSpeech(temperature));
        Assert.Equal("Inside: 21.4°C\nThermostat: 22°C", JiboInteractionService.BuildTemperatureScreen(temperature));
    }

    [Fact]
    public void ReadTemperature_FallsBackToAverageOfTemperatureSensors()
    {
        const string json = """
        [
          {"entity_id":"sensor.living_temp","state":"20.0","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}},
          {"entity_id":"sensor.office_temp","state":"22.0","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}},
          {"entity_id":"sensor.attic_temp","state":"unavailable","attributes":{"device_class":"temperature"}},
          {"entity_id":"sensor.humidity","state":"45","attributes":{"device_class":"humidity"}}
        ]
        """;

        var temperature = JiboInteractionService.ReadTemperature(json);

        Assert.Equal(21, temperature.Inside);
        Assert.Null(temperature.Target);
        Assert.Equal("It's 21 degrees inside.", JiboInteractionService.BuildTemperatureSpeech(temperature));
    }

    [Fact]
    public void ReadTemperature_DescribesHeatCoolRangeWithoutInsideReading()
    {
        const string json = """
        [{"entity_id":"climate.main","state":"heat_cool","attributes":{"target_temp_low":19,"target_temp_high":24}}]
        """;

        var temperature = JiboInteractionService.ReadTemperature(json);

        Assert.Equal("The thermostat is set between 19 and 24.", JiboInteractionService.BuildTemperatureSpeech(temperature));
        Assert.Equal("Thermostat: 19°–24°", JiboInteractionService.BuildTemperatureScreen(temperature));
    }

    [Fact]
    public void ReadTemperature_IsEmptyWithoutTemperatureEntities()
    {
        const string json = """
        [{"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen"}}]
        """;

        var temperature = JiboInteractionService.ReadTemperature(json);

        Assert.True(temperature.IsEmpty);
        Assert.Equal("", JiboInteractionService.BuildTemperatureSpeech(temperature));
        Assert.Equal("", JiboInteractionService.BuildTemperatureScreen(temperature));
    }
}
