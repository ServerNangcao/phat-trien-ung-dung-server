using System.Collections.Generic;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orders.Internal.PaymentServices;
using Xunit;

namespace Unit.Tests.Payment;

public class MoMoPaymentServiceTests
{
    private readonly MoMoPaymentService _service;
    private const string TestSecretKey = "TESTSECRETKEY12345678901234567890123456";

    public MoMoPaymentServiceTests()
    {
        var options = Options.Create(new MoMoOptions
        {
            PartnerCode = "TESTPARTNER",
            AccessKey = "TESTACCESSKEY",
            SecretKey = TestSecretKey,
        });
        _service = new MoMoPaymentService(options, NullLogger<MoMoPaymentService>.Instance);
    }

    [Fact]
    public void VerifyIpnSignature_ValidParams_ReturnsTrue()
    {
        // Arrange - Create valid IPN params (sorted alphabetically, no signature)
        var ipnParams = new Dictionary<string, string>
        {
            ["partnerCode"] = "TESTPARTNER",
            ["accessKey"] = "TESTACCESSKEY",
            ["requestId"] = "TESTREQUESTID123",
            ["amount"] = "100000",
            ["orderId"] = "ORD123456",
            ["orderInfo"] = "Test order",
            ["orderType"] = "test",
            ["transId"] = "TRANS123456",
            ["resultCode"] = "0",
            ["message"] = "Success",
            ["payType"] = "test",
            ["responseTime"] = "20261105090000",
            ["extraData"] = ""
        };

        // Calculate the expected signature
        var ordered = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ipnParams)
        {
            if (string.Equals(kv.Key, "signature", StringComparison.OrdinalIgnoreCase))
                continue;
            ordered[kv.Key] = kv.Value;
        }
        var rawData = string.Join("&", ordered.Select(kv => $"{kv.Key}={kv.Value}"));
        var expectedHash = MoMoPaymentService.HmacSha512(TestSecretKey, rawData);

        // Act
        var result = _service.VerifyIpnSignature(ipnParams, expectedHash);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void VerifyIpnSignature_TamperedAmount_ReturnsFalse()
    {
        // Arrange - Valid params but tampered amount
        var ipnParams = new Dictionary<string, string>
        {
            ["partnerCode"] = "TESTPARTNER",
            ["accessKey"] = "TESTACCESSKEY",
            ["requestId"] = "TESTREQUESTID123",
            ["amount"] = "100000", // original amount
            ["orderId"] = "ORD123456",
            ["orderInfo"] = "Test order",
            ["orderType"] = "test",
            ["transId"] = "TRANS123456",
            ["resultCode"] = "0",
            ["message"] = "Success",
            ["payType"] = "test",
            ["responseTime"] = "20261105090000",
            ["extraData"] = ""
        };

        var ordered = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ipnParams)
        {
            if (string.Equals(kv.Key, "signature", StringComparison.OrdinalIgnoreCase))
                continue;
            ordered[kv.Key] = kv.Value;
        }
        var rawData = string.Join("&", ordered.Select(kv => $"{kv.Key}={kv.Value}"));
        var expectedHash = MoMoPaymentService.HmacSha512(TestSecretKey, rawData);

        // Tamper amount
        ipnParams["amount"] = "200000";

        // Act
        var result = _service.VerifyIpnSignature(ipnParams, expectedHash);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void VerifyIpnSignature_EmptyValuesIncluded_ReturnsTrue()
    {
        // Arrange - Actual implementation includes ALL keys except "signature", even empty values
        var ipnParams = new Dictionary<string, string>
        {
            ["partnerCode"] = "TESTPARTNER",
            ["accessKey"] = "TESTACCESSKEY",
            ["requestId"] = "TESTREQUESTID123",
            ["amount"] = "100000",
            ["orderId"] = "ORD123456",
            ["orderInfo"] = "Test order",
            ["orderType"] = "test",
            ["transId"] = "TRANS123456",
            ["resultCode"] = "0",
            ["message"] = "Success",
            ["payType"] = "test",
            ["responseTime"] = "",
            ["extraData"] = ""
        };

        // Calculate the expected signature - implementation includes empty values
        var ordered = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ipnParams)
        {
            if (string.Equals(kv.Key, "signature", StringComparison.OrdinalIgnoreCase))
                continue;
            ordered[kv.Key] = kv.Value; // Empty values ARE included
        }
        var rawData = string.Join("&", ordered.Select(kv => $"{kv.Key}={kv.Value}"));
        var expectedHash = MoMoPaymentService.HmacSha512(TestSecretKey, rawData);

        // Act
        var result = _service.VerifyIpnSignature(ipnParams, expectedHash);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void VerifyIpnSignature_ExcludesSignatureFromCalculation_ReturnsTrue()
    {
        // Arrange - signature field should be excluded from signing
        var ipnParams = new Dictionary<string, string>
        {
            ["partnerCode"] = "TESTPARTNER",
            ["accessKey"] = "TESTACCESSKEY",
            ["requestId"] = "TESTREQUESTID123",
            ["amount"] = "100000",
            ["orderId"] = "ORD123456",
            ["orderInfo"] = "Test order",
            ["orderType"] = "test",
            ["transId"] = "TRANS123456",
            ["resultCode"] = "0",
            ["message"] = "Success",
            ["payType"] = "test",
            ["responseTime"] = "20261105090000",
            ["extraData"] = "",
            ["signature"] = "somehashvalue" // should be excluded
        };

        var ordered = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ipnParams)
        {
            if (string.Equals(kv.Key, "signature", StringComparison.OrdinalIgnoreCase))
                continue;
            ordered[kv.Key] = kv.Value;
        }
        var rawData = string.Join("&", ordered.Select(kv => $"{kv.Key}={kv.Value}"));
        var expectedHash = MoMoPaymentService.HmacSha512(TestSecretKey, rawData);

        // Act - pass hash that matches (signature excluded)
        var result = _service.VerifyIpnSignature(ipnParams, expectedHash);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void ParseIpnJson_NumberPreservedAsRawText_ReturnsTrue()
    {
        // Critical: amount must stay as raw JSON number for HMAC
        var json = """{"amount": 100000, "orderId": "ORD123", "extraData": {}}""";
        var dict = MoMoPaymentService.ParseIpnJson(json);
        Assert.Equal("100000", dict["amount"]); // NOT "100000.0"
        Assert.Equal("ORD123", dict["orderId"]);
    }

    [Fact]
    public void ParseIpnJson_ObjectPreservedAsCompactJson_ReturnsTrue()
    {
        var json = """{"amount": 100000, "metadata": {"key": "value"}}""";
        var dict = MoMoPaymentService.ParseIpnJson(json);
        Assert.Equal("{\"key\": \"value\"}", dict["metadata"]);
    }

    [Fact]
    public void ParseIpnJson_ArrayPreservedAsCompactJson_ReturnsTrue()
    {
        var json = """{"amount": 100000, "tags": ["a", "b"]}""";
        var dict = MoMoPaymentService.ParseIpnJson(json);
        Assert.Equal("[\"a\", \"b\"]", dict["tags"]);
    }

    [Fact]
    public void ParseIpnJson_AmountAsIntegerInJson_ReturnsIntegerNotFloat()
    {
        var json = """{"amount": 50000}""";
        var dict = MoMoPaymentService.ParseIpnJson(json);
        // Integer values from JSON should stay as raw text without decimal
        Assert.Equal("50000", dict["amount"]);
    }
}
