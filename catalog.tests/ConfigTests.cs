using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using Catalog;
using Xunit;

namespace Catalog.Tests;

public class ConfigTests
{
    private const string MainAccountName = "mainaccount";
    private const string MainConnectionString = "DefaultEndpointsProtocol=https;AccountName=mainaccount;AccountKey=ZmFrZUtleQ==;EndpointSuffix=core.windows.net";
    private const string SupportDocsAccountName = "supportdocsaccount";
    private const string SupportDocsConnectionString = "DefaultEndpointsProtocol=https;AccountName=supportdocsaccount;AccountKey=ZmFrZUtleQ==;EndpointSuffix=core.windows.net";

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
            CONFIDENCE_LEVEL = decimal.Parse(confidenceLevel, CultureInfo.InvariantCulture)
        };
        var errors = new List<ValidationResult>();

        Assert.False(Validator.TryValidateObject(config, new ValidationContext(config), errors, true));
        Assert.Contains(errors, error => error.MemberNames.Contains(nameof(Config.CONFIDENCE_LEVEL)));
    }

    [Theory]
    [InlineData("0.95", 10000)]
    [InlineData("0.5", 1)]
    [InlineData("0.0000000000000000000000000001", 2)]
    [InlineData("0.9999999999999999999999999999", int.MaxValue)]
    public void Validate_AcceptsValidStatisticsSettings(string confidenceLevel, int sampleCount)
    {
        var config = new Config
        {
            AZURE_STORAGE_ACCOUNT_NAME = MainAccountName,
            CONFIDENCE_LEVEL = decimal.Parse(confidenceLevel, CultureInfo.InvariantCulture),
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
