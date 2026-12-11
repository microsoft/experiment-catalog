using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Catalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetBricks;
using Xunit;

namespace Catalog.Tests;

public class ConfigTests
{
    private const string MainAccountName = "mainaccount";
    private const string MainConnectionString = "DefaultEndpointsProtocol=https;AccountName=mainaccount;AccountKey=ZmFrZUtleQ==;EndpointSuffix=core.windows.net";
    private const string SupportDocsAccountName = "supportdocsaccount";
    private const string SupportDocsConnectionString = "DefaultEndpointsProtocol=https;AccountName=supportdocsaccount;AccountKey=ZmFrZUtleQ==;EndpointSuffix=core.windows.net";

    // NetBricks registers each config type once process-wide; reuse descriptors, not factory instances.
    private static readonly IServiceCollection LoaderServices = new ServiceCollection()
        .AddLogging()
        .AddConfig<IConfig, Config>();

    [Theory]
    [InlineData("en-US", "0.95", 0.95, 250, 9749)]
    [InlineData("en-US", "0.5032", 0.5032, 2484, 7515)]
    [InlineData("de-DE", "0,5032", 0.5032, 2484, 7515)]
    public async Task ProductionLoader_AcceptsConfidenceOverridesUsingCurrentCulture(
        string culture, string value, double expected, int expectedLower, int expectedUpper)
    {
        var config = await LoadConfigAsync(value, culture);

        Assert.Equal(expected, config.CONFIDENCE_LEVEL);
        Assert.Equal((expectedLower, expectedUpper),
            CalculateStatisticsService.CalculateConfidenceIntervalIndices(10000, (decimal)config.CONFIDENCE_LEVEL));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(10000)]
    [InlineData(int.MaxValue)]
    public async Task ProductionLoader_TwoDecimalConfidenceLevelsPreservePercentileCutoffs(int sampleCount)
    {
        for (var percent = 1; percent < 100; percent++)
        {
            var value = (percent / 100m).ToString("0.00", CultureInfo.InvariantCulture);
            var config = await LoadConfigAsync(value, "en-US");
            var expectedLower = (int)Math.Min(
                (long)sampleCount * (100 - percent) / 200,
                (sampleCount - 1) / 2);

            Assert.Equal(
                (expectedLower, sampleCount - 1 - expectedLower),
                CalculateStatisticsService.CalculateConfidenceIntervalIndices(
                    sampleCount, (decimal)config.CONFIDENCE_LEVEL));
        }
    }

    [Theory]
    [InlineData(-0.5)]
    [InlineData(0.0)]
    [InlineData(1.0)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task ProductionLoader_RejectsInvalidConfidenceAfterBinding(double confidenceLevel)
    {
        var value = confidenceLevel.ToString("R", CultureInfo.GetCultureInfo("en-US"));

        var error = await Assert.ThrowsAsync<ValidationException>(() => LoadConfigAsync(value, "en-US"));

        Assert.Contains("CONFIDENCE_LEVEL must be greater than 0 and less than 1.", error.Message);
        Assert.DoesNotContain("Unsupported type", error.Message);
    }

    private static async Task<IConfig> LoadConfigAsync(string value, string culture)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AZURE_STORAGE_ACCOUNT_NAME"] = MainAccountName,
                ["CONFIDENCE_LEVEL"] = value,
            }).Build();
            IServiceCollection services = new ServiceCollection();
            foreach (var descriptor in LoaderServices) services.Add(descriptor);
            services.AddSingleton<IConfiguration>(configuration);
            await using var provider = services.BuildServiceProvider();
            return await provider.GetRequiredService<IConfigFactory<IConfig>>().GetAsync();
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void Validate_RejectsNonPositiveStatisticsSampleCount(int sampleCount)
    {
        var config = new Config
        {
            AZURE_STORAGE_ACCOUNT_NAME = MainAccountName,
            CALC_PVALUES_USING_X_SAMPLES = sampleCount
        };
        var errors = new List<ValidationResult>();

        Assert.False(Validator.TryValidateObject(config, new ValidationContext(config), errors, true));
        Assert.Contains(errors, error => error.MemberNames.Contains(nameof(Config.CALC_PVALUES_USING_X_SAMPLES)));
    }

    [Theory]
    [InlineData("-0.5")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("1.1")]
    public void Validate_RejectsConfidenceLevelOutsideOpenUnitInterval(string confidenceLevel)
    {
        var config = new Config
        {
            AZURE_STORAGE_ACCOUNT_NAME = MainAccountName,
            CONFIDENCE_LEVEL = double.Parse(confidenceLevel, CultureInfo.InvariantCulture)
        };
        var errors = new List<ValidationResult>();

        Assert.False(Validator.TryValidateObject(config, new ValidationContext(config), errors, true));
        Assert.Contains(errors, error => error.MemberNames.Contains(nameof(Config.CONFIDENCE_LEVEL)));
    }

    [Theory]
    [InlineData("0.95", 10000)]
    [InlineData("0.5", 1)]
    [InlineData("0.0000000000000000000000000001", 2)]
    [InlineData("0.9999999999999999", int.MaxValue)]
    public void Validate_AcceptsValidStatisticsSettings(string confidenceLevel, int sampleCount)
    {
        var config = new Config
        {
            AZURE_STORAGE_ACCOUNT_NAME = MainAccountName,
            CONFIDENCE_LEVEL = double.Parse(confidenceLevel, CultureInfo.InvariantCulture),
            CALC_PVALUES_USING_X_SAMPLES = sampleCount
        };
        var errors = new List<ValidationResult>();

        Assert.True(Validator.TryValidateObject(config, new ValidationContext(config), errors, true));
        Assert.Empty(errors);
    }

    [Fact]
    public void CustomAggregateDefaults_AreRunawayProtectionNotPerformanceLimits()
    {
        var config = new Config();

        Assert.Null(config.CUSTOM_AGGREGATE_FUNCTIONS_PATH);
        Assert.Equal("python3", config.CUSTOM_AGGREGATE_PYTHON_EXECUTABLE);
        Assert.Equal(30, config.CUSTOM_AGGREGATE_TIMEOUT_SECONDS);
    }

    [Theory]
    [MemberData(nameof(SupportDocsStorageDefaultData))]
    public void ApplySupportDocsStorageDefaults_PreservesIndependentAuthOptions(
        string? mainAccountName,
        string? mainConnectionString,
        string? supportDocsAccountName,
        string? supportDocsConnectionString,
        string? expectedSupportDocsAccountName,
        string? expectedSupportDocsConnectionString)
    {
        var config = new Config
        {
            AZURE_STORAGE_ACCOUNT_NAME = mainAccountName,
            AZURE_STORAGE_ACCOUNT_CONNSTRING = mainConnectionString,
            AZURE_STORAGE_ACCOUNT_NAME_FOR_SUPPORT_DOCS = supportDocsAccountName,
            AZURE_STORAGE_ACCOUNT_CONNSTRING_FOR_SUPPORT_DOCS = supportDocsConnectionString
        };

        config.ApplySupportDocsStorageDefaults();

        Assert.Equal(expectedSupportDocsAccountName, config.AZURE_STORAGE_ACCOUNT_NAME_FOR_SUPPORT_DOCS);
        Assert.Equal(expectedSupportDocsConnectionString, config.AZURE_STORAGE_ACCOUNT_CONNSTRING_FOR_SUPPORT_DOCS);
    }

    public static IEnumerable<object?[]> SupportDocsStorageDefaultData()
    {
        yield return new object?[]
        {
            MainAccountName,
            null,
            null,
            null,
            MainAccountName,
            null
        };

        yield return new object?[]
        {
            null,
            MainConnectionString,
            null,
            null,
            null,
            MainConnectionString
        };

        yield return new object?[]
        {
            MainAccountName,
            null,
            SupportDocsAccountName,
            null,
            SupportDocsAccountName,
            null
        };

        yield return new object?[]
        {
            MainAccountName,
            null,
            null,
            SupportDocsConnectionString,
            null,
            SupportDocsConnectionString
        };

        yield return new object?[]
        {
            null,
            MainConnectionString,
            SupportDocsAccountName,
            null,
            SupportDocsAccountName,
            null
        };

        yield return new object?[]
        {
            null,
            MainConnectionString,
            null,
            SupportDocsConnectionString,
            null,
            SupportDocsConnectionString
        };
    }
}
