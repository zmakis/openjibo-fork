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
    [InlineData("how's home", true)]
    [InlineData("home status", true)]
    [InlineData("what's happening at home", true)]
    [InlineData("what is happening at the house?", true)]
    [InlineData("what's going on at home", true)]
    [InlineData("how's it going at home", true)]
    [InlineData("how are things at the house", true)]
    [InlineData("how is everything at home, jibo?", true)]
    [InlineData("hows my home", true)]
    [InlineData("anything new at home", true)]
    [InlineData("give me a status update on the house", true)]
    [InlineData("hey jibo, house report please!", true)]
    [InlineData("how warm is it inside please", true)]
    [InlineData("how's the weather at home", false)]
    [InlineData("what's the weather at home", false)]
    [InlineData("is there a home assistant update", false)]
    [InlineData("i'm going home", false)]
    [InlineData("what's happening", false)]
    [InlineData("how's it going", false)]
    [InlineData("turn on the kitchen lights", false)]
    [InlineData("turn the lights off", false)]
    public void IsHouseReportRequest_MatchesReportPhrases(string text, bool expected)
    {
        Assert.Equal(expected, JiboInteractionService.IsHouseReportRequest(text));
    }

    [Fact]
    public void ReadLights_GroupStandsInForItsMembersAndUnavailableIsSkipped()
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

        // "Downstairs" is a group of light.kitchen, so Kitchen is not listed on its own.
        Assert.Equal(3, total);
        Assert.Equal(new[] { "Downstairs", "porch" }, on);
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

    private const string HouseLightsJson = """
    [
      {"entity_id":"light.all","state":"on","attributes":{"friendly_name":"All lights","entity_id":["light.dining_b1","light.kitchen_strip","light.kitchen_table","light.hall_upper"]}},
      {"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen","entity_id":["light.kitchen_strip","light.kitchen_table"]}},
      {"entity_id":"light.kitchen_strip","state":"on","attributes":{"friendly_name":"Kitchen lightstrip"}},
      {"entity_id":"light.kitchen_table","state":"off","attributes":{"friendly_name":"Kitchen table"}},
      {"entity_id":"light.kitchen_strip_old","state":"on","attributes":{"friendly_name":"Kitchen lightstrip"}},
      {"entity_id":"light.hall","state":"off","attributes":{"friendly_name":"Hall","entity_id":["light.hall_upper"]}},
      {"entity_id":"light.hall_upper","state":"off","attributes":{"friendly_name":"Upper stairs"}},
      {"entity_id":"light.dining_b1","state":"on","attributes":{"friendly_name":"Dinning cendelier b1"}},
      {"entity_id":"light.dining_b2","state":"on","attributes":{"friendly_name":"Dinning cendelier b2"}},
      {"entity_id":"light.dining_b3","state":"on","attributes":{"friendly_name":"Dinning cendlier b3"}},
      {"entity_id":"light.dining_b4","state":"unavailable","attributes":{"friendly_name":"Dinning cendelier b4"}},
      {"entity_id":"light.dining_b1_copy","state":"on","attributes":{"friendly_name":"Dinning  cendelier B1"}},
      {"entity_id":"light.bathroom","state":"on","attributes":{"friendly_name":"Bathroom"}},
      {"entity_id":"light.bathroom_copy","state":"off","attributes":{"friendly_name":"bathroom"}}
    ]
    """;

    private static readonly Dictionary<string, string> HouseAreas = new()
    {
        ["light.kitchen"] = "Kitchen",
        ["light.hall"] = "Hall",
        ["light.dining_b1"] = "Dinning",
        ["light.dining_b2"] = "Dinning",
    };

    [Fact]
    public void ReadLightItems_GroupsFixturesDuplicatesAndRooms()
    {
        var aliases = JiboInteractionService.ParseNameAliases("Dinning cendelier=Dining chandelier; Dinning=Dining");

        var lights = JiboInteractionService.ReadLightItems(HouseLightsJson, HouseAreas, aliases);

        // House-wide "All lights" is left out; Kitchen and Hall groups replace their members (and the
        // same-named copy of "Kitchen lightstrip"); the four bulbs (one with a typo) are one chandelier;
        // the two "Bathroom" entities are one light.
        Assert.Equal(
            new[]
            {
                new JiboInteractionService.HouseLight("Dining chandelier", "Dining", true),
                new JiboInteractionService.HouseLight("Hall lights", "Hall", false),
                new JiboInteractionService.HouseLight("Kitchen lights", "Kitchen", true),
                new JiboInteractionService.HouseLight("Bathroom", null, true),
            },
            lights);
    }

    [Fact]
    public void LightsSpeechAndScreen_GoRoomByRoom()
    {
        var aliases = JiboInteractionService.ParseNameAliases("Dinning cendelier=Dining chandelier;Dinning=Dining");
        var lights = JiboInteractionService.ReadLightItems(HouseLightsJson, HouseAreas, aliases);

        Assert.Equal(
            "3 of 4 lights are on. Dining: Dining chandelier. Kitchen lights. Other: Bathroom.",
            JiboInteractionService.BuildLightsSpeech(lights));
        Assert.Equal(
            "House\nLights on: 3 / 4\nDining: Dining chandelier\nKitchen lights\nOther: Bathroom",
            JiboInteractionService.BuildLightsScreen(lights));
    }

    [Fact]
    public void LightsSpeech_WithoutRoomsKeepsTheFlatList()
    {
        var lights = JiboInteractionService.ReadLightItems(HouseLightsJson);

        Assert.Equal(
            "3 of 4 lights are on: Bathroom, Dinning cendelier and Kitchen.",
            JiboInteractionService.BuildLightsSpeech(lights));
    }

    [Fact]
    public void LightsSpeech_SingleLightNamesItsRoom()
    {
        JiboInteractionService.HouseLight[] lights =
        [
            new("Fridge light", "Kitchen", true),
            new("Hall lights", "Hall", false),
        ];

        Assert.Equal("Only one light is on: Fridge light, in Kitchen. The other 1 are off.",
            JiboInteractionService.BuildLightsSpeech(lights));
    }

    [Fact]
    public void LightsSpeech_ManyLightsListsRoomsOnly()
    {
        var lights = Enumerable.Range(1, 11)
            .Select(i => new JiboInteractionService.HouseLight($"Lamp {i}", i <= 6 ? "Kitchen" : i <= 10 ? "Office" : null, true))
            .ToList();

        Assert.Equal("11 of 11 lights are on, in Kitchen, Office and other rooms.",
            JiboInteractionService.BuildLightsSpeech(lights));
    }

    [Fact]
    public void ParseLightAreas_SkipsLightsWithoutArea()
    {
        var areas = JiboInteractionService.ParseLightAreas("light.a|Kitchen\nlight.b|\nlight.c|None\nlight.d| Master  Bedroom \n");

        Assert.Equal(2, areas.Count);
        Assert.Equal("Kitchen", areas["light.a"]);
        Assert.Equal("Master Bedroom", areas["light.d"]);
    }

    [Theory]
    [InlineData("how's the temperature", true)]
    [InlineData("How is the temperature?", true)]
    [InlineData("hows the temperature jibo", true)]
    [InlineData("how\u2019s the temperature in here", true)]
    [InlineData("how's the temperature at home", true)]
    [InlineData("how's the temperature in paris", false)]
    [InlineData("how's the temperature tomorrow", false)]
    [InlineData("how's the temperature outside", false)]
    [InlineData("what's the weather", false)]
    public void IsInsideTemperatureRequest_OnlyWithoutPlaceOrDay(string text, bool expected)
    {
        Assert.Equal(expected, JiboInteractionService.IsInsideTemperatureRequest(text));
    }

    [Fact]
    public void LightsSpeech_SaysTheRoomOnceWhenTheLightIsNamedAfterIt()
    {
        JiboInteractionService.HouseLight[] lights =
        [
            new("Foyer", "Foyer", true),
            new("Fridge light", "Kitchen", true),
            new("Kitchen lights", "Kitchen", true),
            new("Hall lights", "Hall", false),
        ];

        Assert.Equal("3 of 4 lights are on. Foyer. Kitchen: Fridge light and Kitchen lights.",
            JiboInteractionService.BuildLightsSpeech(lights));
        Assert.Equal("House\nLights on: 3 / 4\nFoyer\nKitchen: Fridge light, Kitchen lights",
            JiboInteractionService.BuildLightsScreen(lights));
        Assert.Equal("Only one light is on: Foyer. The other 1 are off.",
            JiboInteractionService.BuildLightsSpeech([new("Foyer", "Foyer", true), new("Hall lights", "Hall", false)]));
    }

    [Fact]
    public void ReadLightItems_DropsTheBrilliantBrandWord()
    {
        const string json = """
        [
          {"entity_id":"light.fridge","state":"on","attributes":{"friendly_name":"Kitchen Brilliant Fridge Light"}},
          {"entity_id":"light.table","state":"off","attributes":{"friendly_name":"Kitchen brilliant Kitchen Table"}}
        ]
        """;

        var lights = JiboInteractionService.ReadLightItems(json);

        Assert.Equal(new[] { "Kitchen Fridge Light", "Kitchen Table" }, lights.Select(l => l.Name));
    }

    private static readonly JiboInteractionService.HousePowerSettings PowerSettings =
        new("sensor.server_room_ups1", "UPS 1", 50, 20, new HashSet<string>(["sensor.phone_battery_level"]));

    private static string PowerJson(string status, string charge, string runtime, string meterBattery = "60") => $$$"""
    [
      {"entity_id":"sensor.server_room_ups1_status_data","state":"{{{status}}}","attributes":{}},
      {"entity_id":"sensor.server_room_ups1_battery_charge","state":"{{{charge}}}","attributes":{"device_class":"battery","unit_of_measurement":"%"}},
      {"entity_id":"sensor.server_room_ups1_battery_runtime","state":"{{{runtime}}}","attributes":{"device_class":"duration","unit_of_measurement":"s"}},
      {"entity_id":"sensor.server_room_battery","state":"{{{meterBattery}}}","attributes":{"device_class":"battery","unit_of_measurement":"%","friendly_name":"Server room meter Battery"}},
      {"entity_id":"sensor.phone_battery_level","state":"5","attributes":{"device_class":"battery","unit_of_measurement":"%","friendly_name":"Phone Battery level"}},
      {"entity_id":"sensor.camera_battery","state":"unavailable","attributes":{"device_class":"battery","unit_of_measurement":"%","friendly_name":"Camera Battery"}}
    ]
    """;

    [Fact]
    public void PowerAlerts_UpsOnBatteryWithMinutesLeft()
    {
        var alerts = JiboInteractionService.ReadPowerAlerts(PowerJson("OB DISCHRG", "80", "750"), PowerSettings);

        var ups = Assert.Single(alerts);
        Assert.Equal("Warning, UPS 1 is on battery: 80 percent, about 13 minutes left.", ups.Speech);
        Assert.Equal("! UPS 1 on battery: 80%, 13 min", ups.Screen);
    }

    [Fact]
    public void PowerAlerts_UpsChargeBelow50OnMains()
    {
        var ups = Assert.Single(JiboInteractionService.ReadPowerAlerts(PowerJson("OL CHRG", "42", "1800"), PowerSettings));

        Assert.Equal("Warning, UPS 1 battery is low: 42 percent, about 30 minutes left.", ups.Speech);
    }

    [Fact]
    public void PowerAlerts_LowBatteryFlagIsSaid()
    {
        var ups = Assert.Single(JiboInteractionService.ReadPowerAlerts(PowerJson("OB LB", "9", "60"), PowerSettings));

        Assert.Equal("Warning, UPS 1 is on battery and the battery is low: 9 percent, about 1 minute left.", ups.Speech);
    }

    [Theory]
    [InlineData("OL", "100")]
    [InlineData("OL CHRG", "50")]
    [InlineData("unavailable", "unavailable")]
    public void PowerAlerts_SilentWhenUpsIsFine(string status, string charge)
    {
        Assert.Empty(JiboInteractionService.ReadPowerAlerts(PowerJson(status, charge, "720"), PowerSettings));
    }

    [Fact]
    public void PowerAlerts_LowSensorBatteriesSkipIgnoredAndUnavailable()
    {
        var alerts = JiboInteractionService.ReadPowerAlerts(PowerJson("OL", "100", "720", meterBattery: "15"), PowerSettings,
            JiboInteractionService.ParseNameAliases("Server room meter=Server room sensor"));

        var low = Assert.Single(alerts);
        Assert.Equal("Low battery: Server room sensor 15 percent.", low.Speech);
        Assert.Equal("! Low battery: Server room sensor 15%", low.Screen);
    }

    [Fact]
    public void PowerAlerts_GoBeforeTheReportAfterTemperatureWarnings()
    {
        JiboInteractionService.HouseAlert[] alerts = [new("Warning, UPS 1 is on battery.", "! UPS 1 on battery")];
        var warnings = JiboInteractionService.ReadHouseWarnings(WarningJson("31", "-16"), Limits);

        var speech = JiboInteractionService.PrependWarningSpeech(warnings, JiboInteractionService.PrependAlertSpeech(alerts, "Report."));
        var screen = JiboInteractionService.InsertWarningScreen(warnings, JiboInteractionService.InsertAlertScreen(alerts, "House\nLights on: 0 / 3"));

        Assert.Equal("Warning, the server room is 31 degrees. Warning, UPS 1 is on battery. Report.", speech);
        Assert.Equal("House\n! Server room: 31°C\n! UPS 1 on battery\nLights on: 0 / 3", screen);
    }
}
