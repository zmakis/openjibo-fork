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
    [InlineData("home report", true)]
    [InlineData("how's the home", true)]
    [InlineData("how’s the house", true)]
    [InlineData("hows the home", true)]
    [InlineData("what's the temperature inside", true)]
    [InlineData("what is the temperature inside the house", true)]
    [InlineData("what's the inside temperature", true)]
    [InlineData("how warm is it inside", true)]
    [InlineData("how cold is it inside the house", true)]
    [InlineData("what's it like inside the house", true)]
    [InlineData("what's the weather", false)]
    [InlineData("what's the temperature outside", false)]
    [InlineData("the cat is inside the house", false)]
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

    private const string MixedSensorsJson = """
    [
      {"entity_id":"sensor.living_temp","state":"21.0","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}},
      {"entity_id":"sensor.kitchen_temp","state":"23.0","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}},
      {"entity_id":"sensor.server_room_temp","state":"29.8","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}},
      {"entity_id":"sensor.garage_freezer_temp","state":"-16.6","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}},
      {"entity_id":"sensor.hall_temp","state":"unavailable","attributes":{"device_class":"temperature"}}
    ]
    """;

    [Fact]
    public void ReadTemperature_UsesOnlyConfiguredInsideSensors()
    {
        var temperature = JiboInteractionService.ReadTemperature(
            MixedSensorsJson, ["sensor.living_temp", "SENSOR.KITCHEN_TEMP", "sensor.hall_temp"]);

        Assert.Equal(22, temperature.Inside);
        Assert.Equal("°C", temperature.Unit);
    }

    [Fact]
    public void ReadTemperature_EmptyInsideSensorListKeepsAveragingEverySensor()
    {
        var temperature = JiboInteractionService.ReadTemperature(MixedSensorsJson, []);

        Assert.Equal((21.0 + 23.0 + 29.8 - 16.6) / 4, temperature.Inside!.Value, 6);
    }

    [Fact]
    public void ReadTemperature_ConfiguredSensorsUnavailable_FallsBackToThermostatNotOtherSensors()
    {
        const string json = """
        [
          {"entity_id":"sensor.living_temp","state":"unavailable","attributes":{"device_class":"temperature"}},
          {"entity_id":"sensor.server_room_temp","state":"29.8","attributes":{"device_class":"temperature"}},
          {"entity_id":"climate.hall","state":"heat","attributes":{"current_temperature":20.5,"temperature":21}}
        ]
        """;

        Assert.Equal(20.5, JiboInteractionService.ReadTemperature(json, ["sensor.living_temp"]).Inside);
        Assert.Null(JiboInteractionService.ReadTemperature(MixedSensorsJson, ["sensor.hall_temp"]).Inside);
    }

    private static readonly JiboInteractionService.HouseWarningLimit[] Limits =
    [
        new(JiboInteractionService.ServerRoomSensor, "the server room", 30),
        new(JiboInteractionService.GarageFreezerSensor, "the garage freezer", -10),
    ];

    private static string WarningJson(string serverRoom, string freezer) => $$$"""
    [
      {"entity_id":"sensor.server_room_temperature","state":"{{{serverRoom}}}","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}},
      {"entity_id":"sensor.garaz_garaz_freezer_temperature","state":"{{{freezer}}}","attributes":{"device_class":"temperature","unit_of_measurement":"°C"}}
    ]
    """;

    [Fact]
    public void Warnings_StartTheReportWhenServerRoomOrFreezerIsTooWarm()
    {
        var warnings = JiboInteractionService.ReadHouseWarnings(WarningJson("31.24", "-8.4"), Limits);

        Assert.Equal(
            "Warning, the server room is 31.2 degrees. Warning, the garage freezer is minus 8.4 degrees. All 3 lights in the house are off.",
            JiboInteractionService.PrependWarningSpeech(warnings, "All 3 lights in the house are off."));
        Assert.Equal(
            "House\n! Server room: 31.2°C\n! Garage freezer: -8.4°C\nLights on: 0 / 3",
            JiboInteractionService.InsertWarningScreen(warnings, "House\nLights on: 0 / 3"));
    }

    [Theory]
    [InlineData("30", "-10")]          // exactly at the limit is fine
    [InlineData("29.8", "-16.6")]
    [InlineData("unavailable", "unknown")]
    public void Warnings_AreSilentWhenWithinLimitsOrUnavailable(string serverRoom, string freezer)
    {
        var warnings = JiboInteractionService.ReadHouseWarnings(WarningJson(serverRoom, freezer), Limits);

        Assert.Empty(warnings);
        Assert.Equal("Report.", JiboInteractionService.PrependWarningSpeech(warnings, "Report."));
    }

    [Fact]
    public void WarningLimits_DefaultTo30AndMinus10()
    {
        var limits = JiboInteractionService.HouseWarningLimits();

        Assert.Contains(limits, l => l.EntityId == JiboInteractionService.ServerRoomSensor && l.Max == 30);
        Assert.Contains(limits, l => l.EntityId == JiboInteractionService.GarageFreezerSensor && l.Max == -10);
    }
}
