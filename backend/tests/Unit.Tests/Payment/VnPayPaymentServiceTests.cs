using System.Collections.Generic;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orders.Internal.PaymentServices;
using Xunit;

namespace Unit.Tests.Payment;

public class VnPayPaymentServiceTests
{
    private readonly VnPayPaymentService _service;
    private const string TestHashSecret = "TESTSECRET123456789012345678901234";

    public VnPayPaymentServiceTests()
    {
        var options = Options.Create(new VnPayOptions
        {
            TmnCode = "TESTTMN",
            HashSecret = TestHashSecret,
            CreateUrl = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html"
        });
        _service = new VnPayPaymentService(options, NullLogger<VnPayPaymentService>.Instance);
    }

    [Fact]
    public void VerifyIpnSignature_ValidParams_ReturnsTrue()
    {
        // Arrange
        var paramsDict = new Dictionary<string, string>
        {
            ["vnp_Version"] = "2.1.0",
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = "TESTTMN",
            ["vnp_Amount"] = "10000000",
            ["vnp_CurrCode"] = "VND",
            ["vnp_TxnRef"] = "ORDER123",
            ["vnp_OrderInfo"] = "Test order",
            ["vnp_OrderType"] = "billpayment",
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = "123456",
            ["vnp_BankCode"] = "NCB",
            ["vnp_PayDate"] = "20261105090000",
            ["vnp_CardType"] = "ATM"
        };

        var rawData = VnPayTestHelpers.BuildRawDataForTest(paramsDict);
        var secureHash = VnPayTestHelpers.HmacSha512ForTest(TestHashSecret, rawData);

        // Act
        var result = _service.VerifyIpnSignature(paramsDict, secureHash);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void VerifyIpnSignature_TamperedAmount_ReturnsFalse()
    {
        // Arrange
        var paramsDict = new Dictionary<string, string>
        {
            ["vnp_Version"] = "2.1.0",
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = "TESTTMN",
            ["vnp_Amount"] = "10000000",
            ["vnp_CurrCode"] = "VND",
            ["vnp_TxnRef"] = "ORDER123",
            ["vnp_OrderInfo"] = "Test order",
            ["vnp_OrderType"] = "billpayment",
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = "123456"
        };

        var rawData = VnPayTestHelpers.BuildRawDataForTest(paramsDict);
        var secureHash = VnPayTestHelpers.HmacSha512ForTest(TestHashSecret, rawData);

        // Tamper amount
        paramsDict["vnp_Amount"] = "20000000";

        // Act
        var result = _service.VerifyIpnSignature(paramsDict, secureHash);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void VerifyIpnSignature_EmptyValuesSkipped_ReturnsTrue()
    {
        // Arrange - VNPay spec: empty values excluded from signature
        var paramsDict = new Dictionary<string, string>
        {
            ["vnp_Version"] = "2.1.0",
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = "TESTTMN",
            ["vnp_Amount"] = "10000000",
            ["vnp_CurrCode"] = "VND",
            ["vnp_TxnRef"] = "ORDER123",
            ["vnp_OrderInfo"] = "Test order",
            ["vnp_OrderType"] = "billpayment",
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = "123456",
            ["vnp_BankCode"] = "", // Empty value - should be skipped
            ["vnp_PayDate"] = ""  // Empty value - should be skipped
        };

        var rawData = VnPayTestHelpers.BuildRawDataForTest(paramsDict);
        var secureHash = VnPayTestHelpers.HmacSha512ForTest(TestHashSecret, rawData);

        // Act
        var result = _service.VerifyIpnSignature(paramsDict, secureHash);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void VerifyIpnSignature_CaseInsensitiveKey_ReturnsTrue()
    {
        // Arrange - keys should be case-insensitive
        var paramsDict = new Dictionary<string, string>
        {
            ["VNP_VERSION"] = "2.1.0",           // uppercase
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = "TESTTMN",
            ["vnp_Amount"] = "10000000",
            ["vnp_CurrCode"] = "VND",
            ["vnp_TxnRef"] = "ORDER123",
            ["vnp_OrderInfo"] = "Test order",
            ["vnp_OrderType"] = "billpayment",
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = "123456"
        };

        var rawData = VnPayTestHelpers.BuildRawDataForTest(paramsDict);
        var secureHash = VnPayTestHelpers.HmacSha512ForTest(TestHashSecret, rawData);

        // Act
        var result = _service.VerifyIpnSignature(paramsDict, secureHash);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void VerifyIpnSignature_ExcludesSecureHashFromCalculation_ReturnsTrue()
    {
        // Arrange - vnp_SecureHash should NOT be included in the signed data
        var paramsDict = new Dictionary<string, string>
        {
            ["vnp_Version"] = "2.1.0",
            ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = "TESTTMN",
            ["vnp_Amount"] = "10000000",
            ["vnp_CurrCode"] = "VND",
            ["vnp_TxnRef"] = "ORDER123",
            ["vnp_OrderInfo"] = "Test order",
            ["vnp_OrderType"] = "billpayment",
            ["vnp_ResponseCode"] = "00",
            ["vnp_TransactionStatus"] = "00",
            ["vnp_TransactionNo"] = "123456",
            ["vnp_SecureHash"] = "should_be_excluded"
        };

        var rawData = VnPayTestHelpers.BuildRawDataForTest(paramsDict);
        var secureHash = VnPayTestHelpers.HmacSha512ForTest(TestHashSecret, rawData);

        // Act - pass the secureHash separately (not in paramsDict for signing)
        var paramsForVerify = new Dictionary<string, string>(paramsDict);
        paramsForVerify.Remove("vnp_SecureHash");
        var result = _service.VerifyIpnSignature(paramsForVerify, secureHash);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void GetAmountVnd_ValidAmount_ReturnsCorrectValue()
    {
        // Arrange
        var paramsDict = new Dictionary<string, string>
        {
            ["vnp_Amount"] = "10000000" // VND × 100 = 100,000 VND
        };

        // Act
        var amount = VnPayPaymentService.GetAmountVnd(paramsDict);

        // Assert
        amount.Should().Be(100000m);
    }

    [Fact]
    public void GetResponseCode_ValidCode_ReturnsCode()
    {
        // Arrange
        var paramsDict = new Dictionary<string, string>
        {
            ["vnp_ResponseCode"] = "00"
        };

        // Act
        var code = VnPayPaymentService.GetResponseCode(paramsDict);

        // Assert
        code.Should().Be("00");
    }
}
