using System.ComponentModel.DataAnnotations;
using ConsoleApp.Enums;
using ConsoleApp.Models;
using ConsoleApp.Repositories;
using ConsoleApp.Services;
using Moq;

namespace ConsoleApp.Tests;

public class PaymentEvaluatorTests
{
    // ---------------------------------------------------------------------------
    // Fixture helpers
    // ---------------------------------------------------------------------------

    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();
    private const string BaseIp = "1.2.3.4";
    private const string BaseCurrency = "USD";

    private record Mocks(
        Mock<IUserRepository> UserRepo,
        Mock<IAccountRepository> AccountRepo,
        Mock<IRiskService> RiskService,
        Mock<IGeoService> GeoService,
        Mock<IFeatureFlagService> FeatureFlagService,
        Mock<IPaymentRepository> PaymentRepo,
        Mock<IChargebackRepository> ChargebackRepo);

    private (PaymentEvaluator Sut, Mocks M) CreateSut()
    {
        var m = new Mocks(
            new Mock<IUserRepository>(),
            new Mock<IAccountRepository>(),
            new Mock<IRiskService>(),
            new Mock<IGeoService>(),
            new Mock<IFeatureFlagService>(),
            new Mock<IPaymentRepository>(),
            new Mock<IChargebackRepository>());

        var sut = new PaymentEvaluator(
            m.UserRepo.Object,
            m.AccountRepo.Object,
            m.RiskService.Object,
            m.GeoService.Object,
            m.FeatureFlagService.Object,
            m.PaymentRepo.Object,
            m.ChargebackRepo.Object);

        return (sut, m);
    }

    // Returns a "safe" default setup that will reach the final Approve()
    // unless overridden in a specific test.
    private void SetupDefaults(
        Mocks m,
        User? user = null,
        Account? account = null,
        RiskProfile? risk = null,
        GeoInfo? geo = null,
        IReadOnlyCollection<string>? flags = null,
        int transactionsToday = 0,
        bool hasOpenChargeback = false)
    {
        user ??= MakeUser();
        account ??= MakeAccount();
        risk ??= new RiskProfile(10);
        geo ??= new GeoInfo("US", CountryRisk.Low, isVpn: false);
        flags ??= Array.Empty<string>();

        m.UserRepo
            .Setup(r => r.GetByIdAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);

        m.AccountRepo
            .Setup(r => r.GetByUserIdAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(account);

        m.RiskService
            .Setup(r => r.GetRiskProfileAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(risk);

        m.GeoService
            .Setup(r => r.ResolveAsync(BaseIp, It.IsAny<CancellationToken>()))
            .ReturnsAsync(geo);

        m.FeatureFlagService
            .Setup(r => r.GetFlagsAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(flags);

        m.PaymentRepo
            .Setup(r => r.CountTodayAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transactionsToday);

        m.ChargebackRepo
            .Setup(r => r.HasOpenChargebackAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasOpenChargeback);

        m.PaymentRepo
            .Setup(r => r.RecordAttemptAsync(_userId, It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    private User MakeUser(
        UserTier tier = UserTier.Standard,
        bool isAdmin = false,
        IEnumerable<Role>? roles = null) =>
        new(_userId, _tenantId, tier, isAdmin, roles);

    private Account MakeAccount(
        AccountStatus status = AccountStatus.Active,
        string baseCurrency = BaseCurrency,
        decimal dailyLimit = 10_000m) =>
        new(Guid.NewGuid(), _userId, status, baseCurrency, dailyLimit);

    // ---------------------------------------------------------------------------
    // Guard clauses
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task UserNotFound_ThrowsArgumentException()
    {
        var (sut, m) = CreateSut();
        m.UserRepo
            .Setup(r => r.GetByIdAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp));
    }

    [Fact]
    public async Task AccountNotFound_ThrowsValidationException()
    {
        var (sut, m) = CreateSut();
        m.UserRepo
            .Setup(r => r.GetByIdAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeUser());
        m.AccountRepo
            .Setup(r => r.GetByUserIdAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Account?)null);

        await Assert.ThrowsAsync<ValidationException>(() =>
            sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp));
    }

    // ---------------------------------------------------------------------------
    // Node 1 – VIP early exit (MCDC)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task VipTier_AndSkipRiskFlag_ReturnsApproved()
    {
        // Both conditions true → early Approve, no further checks
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.VIP),
            flags: new[] { "skip_risk_checks_for_vip" });

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task VipTier_WithoutSkipRiskFlag_DoesNotEarlyExit()
    {
        // Tier == VIP but flag absent → condition false → continues evaluation
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.VIP),
            flags: Array.Empty<string>());

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        // Falls through all guards and reaches final Approve
        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task NonVipTier_WithSkipRiskFlag_DoesNotEarlyExit()
    {
        // Flag present but Tier != VIP → condition false → continues evaluation
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.Standard),
            flags: new[] { "skip_risk_checks_for_vip" });

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    // ---------------------------------------------------------------------------
    // Node 2 – Account status (MCDC)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task BlockedAccount_NoAdminOverride_ReturnsRejected()
    {
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(status: AccountStatus.Blocked),
            flags: Array.Empty<string>());

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Account is not allowed to make payments", result.Reason);
    }

    [Fact]
    public async Task ClosedAccount_NoAdminOverride_ReturnsRejected()
    {
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(status: AccountStatus.Closed),
            flags: Array.Empty<string>());

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Account is not allowed to make payments", result.Reason);
    }

    [Fact]
    public async Task BlockedAccount_AdminWithOverrideFlag_ContinuesEvaluation()
    {
        // Status == Blocked but allow_admin_override + isAdmin → inner negation is false → fall through
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(isAdmin: true),
            account: MakeAccount(status: AccountStatus.Blocked),
            flags: new[] { "allow_admin_override" });

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        // Should continue past the account-status check and reach final Approve
        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task SuspendedAccount_ContinuesEvaluation()
    {
        // AccountStatus.Suspended is neither Blocked nor Closed → outer condition false → skip block
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(status: AccountStatus.Suspended));

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    // ---------------------------------------------------------------------------
    // Node 3 – Daily limit (boundary values)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task AmountEqualsDailyLimit_NoHighValueFlag_ReturnsRejected()
    {
        // Boundary: amount >= dailyLimit (equal → should reject)
        var (sut, m) = CreateSut();
        const decimal dailyLimit = 500m;
        SetupDefaults(m,
            account: MakeAccount(dailyLimit: dailyLimit),
            flags: Array.Empty<string>());

        var result = await sut.EvaluatePaymentAsync(_userId, dailyLimit, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Payment exceeds allowed limit", result.Reason);
    }

    [Fact]
    public async Task AmountExceedsDailyLimit_WithHighValueFlag_ContinuesEvaluation()
    {
        // amount >= dailyLimit but allow_high_value_payments flag present → skip reject
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(dailyLimit: 500m),
            flags: new[] { "allow_high_value_payments" });

        var result = await sut.EvaluatePaymentAsync(_userId, 1000m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task AmountBelowDailyLimit_ReturnsApproved()
    {
        // amount < dailyLimit → condition false → fall through to Approve
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(dailyLimit: 500m));

        var result = await sut.EvaluatePaymentAsync(_userId, 499m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    // ---------------------------------------------------------------------------
    // Node 4 – Cross-currency (MCDC)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task SameCurrency_SkipsCrossCurrencyBlock_ReturnsApproved()
    {
        // currency == baseCurrency → outer condition always false → skip entire block
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"));

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, "USD", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task CrossCurrency_NoCrossFlag_HighRiskCountry_MoreThan2Txns_ReturnsEscalated()
    {
        // Outer: currency != base AND !allow_cross_currency → true
        // Inner geo: High → true; transactionsToday (3) > 2 → Escalate
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"),
            risk: new RiskProfile(30),
            geo: new GeoInfo("RU", CountryRisk.High, isVpn: false),
            flags: Array.Empty<string>(),
            transactionsToday: 3);

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, "EUR", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Cross-currency payment requires manual review", result.Reason);
    }

    [Fact]
    public async Task CrossCurrency_NoCrossFlag_HighRiskCountry_RiskScoreAbove75_ReturnsEscalated()
    {
        // Outer true; inner geo High; risk.Score (76) > 75 → Escalate
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"),
            risk: new RiskProfile(76),
            geo: new GeoInfo("RU", CountryRisk.High, isVpn: false),
            flags: Array.Empty<string>(),
            transactionsToday: 0);

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, "EUR", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Cross-currency payment requires manual review", result.Reason);
    }

    [Fact]
    public async Task CrossCurrency_NoCrossFlag_HighRiskCountry_LowActivity_ReturnsRejected()
    {
        // Outer true; inner geo High; transactionsToday(0)<=2 AND risk(30)<=75 → Reject
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"),
            risk: new RiskProfile(30),
            geo: new GeoInfo("RU", CountryRisk.High, isVpn: false),
            flags: Array.Empty<string>(),
            transactionsToday: 0);

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, "EUR", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Cross-currency payment not allowed", result.Reason);
    }

    [Fact]
    public async Task CrossCurrency_NoCrossFlag_VpnDetected_LowActivity_ReturnsRejected()
    {
        // Outer true; inner geo: IsVpn=true → inner true; low activity → Reject
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"),
            risk: new RiskProfile(30),
            geo: new GeoInfo("US", CountryRisk.Low, isVpn: true),
            flags: Array.Empty<string>(),
            transactionsToday: 0);

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, "EUR", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Cross-currency payment not allowed", result.Reason);
    }

    [Fact]
    public async Task CrossCurrency_NoCrossFlag_OpenChargeback_LowActivity_ReturnsRejected()
    {
        // Outer true; inner geo: hasOpenChargeback=true → inner true; low activity → Reject
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"),
            risk: new RiskProfile(30),
            geo: new GeoInfo("US", CountryRisk.Low, isVpn: false),
            flags: Array.Empty<string>(),
            transactionsToday: 0,
            hasOpenChargeback: true);

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, "EUR", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Cross-currency payment not allowed", result.Reason);
    }

    [Fact]
    public async Task CrossCurrency_NoCrossFlag_LowRiskGeo_NoVpn_NoChargeback_ContinuesToNextCheck()
    {
        // Outer true but inner geo condition false (Low, no VPN, no chargeback) → skip, continue
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"),
            risk: new RiskProfile(30),
            geo: new GeoInfo("US", CountryRisk.Low, isVpn: false),
            flags: Array.Empty<string>(),
            transactionsToday: 0,
            hasOpenChargeback: false);

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, "EUR", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task CrossCurrency_WithCrossFlag_AmountOver1000_RiskAbove50_HighRiskGeo_ReturnsEscalated()
    {
        // First OR branch: allow_cross_currency flag present → false
        // Second OR branch: currency != base AND amount(1001)>1000 AND risk(51)>50 → true
        // Outer → true; inner geo High; transactions(3)>2 → Escalate
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"),
            risk: new RiskProfile(51),
            geo: new GeoInfo("RU", CountryRisk.High, isVpn: false),
            flags: new[] { "allow_cross_currency" },
            transactionsToday: 3);

        var result = await sut.EvaluatePaymentAsync(_userId, 1001m, "EUR", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Cross-currency payment requires manual review", result.Reason);
    }

    [Fact]
    public async Task CrossCurrency_WithCrossFlag_AmountOver1000_RiskAtOrBelow50_SkipsCrossCurrencyBlock()
    {
        // First OR branch: allow_cross_currency present → false
        // Second OR branch: risk(50)<=50 → false; entire outer condition → false → skip block
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            account: MakeAccount(baseCurrency: "USD"),
            risk: new RiskProfile(50),
            geo: new GeoInfo("RU", CountryRisk.High, isVpn: false),
            flags: new[] { "allow_cross_currency" },
            transactionsToday: 3);

        var result = await sut.EvaluatePaymentAsync(_userId, 1001m, "EUR", BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    // ---------------------------------------------------------------------------
    // Node 5 – Fraud check (MCDC)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task RiskScore86_HighCountryRisk_NonAdmin_ReturnsRejected()
    {
        // First sub-condition: score(86)>85 AND High → outer true; no admin override → Reject
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            risk: new RiskProfile(86),
            geo: new GeoInfo("RU", CountryRisk.High, isVpn: false),
            flags: Array.Empty<string>());

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Payment flagged as fraudulent", result.Reason);
    }

    [Fact]
    public async Task TransactionsToday6_RiskScore71_NonAdmin_ReturnsRejected()
    {
        // Second sub-condition: transactions(6)>5 AND score(71)>70 → outer true; no override → Reject
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            risk: new RiskProfile(71),
            geo: new GeoInfo("US", CountryRisk.Low, isVpn: false),
            flags: Array.Empty<string>(),
            transactionsToday: 6);

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Payment flagged as fraudulent", result.Reason);
    }

    [Fact]
    public async Task RiskScore86_HighCountryRisk_AdminWithManualOverrideFlag_ReturnsEscalated()
    {
        // Outer fraud condition true; isAdmin AND allow_manual_override_for_risky_payments → Escalate
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(isAdmin: true),
            risk: new RiskProfile(86),
            geo: new GeoInfo("RU", CountryRisk.High, isVpn: false),
            flags: new[] { "allow_manual_override_for_risky_payments" });

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Privileged override required", result.Reason);
    }

    [Fact]
    public async Task RiskScore85_MediumCountryRisk_LowTransactions_SkipsFraudCheck()
    {
        // score(85) NOT >85 → first sub false; transactions(0) NOT >5 → second sub false → skip
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            risk: new RiskProfile(85),
            geo: new GeoInfo("US", CountryRisk.Medium, isVpn: false),
            transactionsToday: 0);

        var result = await sut.EvaluatePaymentAsync(_userId, 100m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    // ---------------------------------------------------------------------------
    // Node 6 – Large payment (MCDC + boundary)
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Amount5001_NonPremiumUser_MediumRisk_MediumCountryRisk_ReturnsEscalated()
    {
        // First OR: amount(5001)>5000 AND Standard(not Premium) → outer true
        // Inner: risk(61)>60 AND Medium → Escalate
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.Standard),
            risk: new RiskProfile(61),
            geo: new GeoInfo("DE", CountryRisk.Medium, isVpn: false));

        var result = await sut.EvaluatePaymentAsync(_userId, 5001m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Large payment requires additional approval", result.Reason);
    }

    [Fact]
    public async Task Amount5000_NonPremiumUser_ReturnsApproved()
    {
        // Boundary: amount(5000) NOT >5000 → first OR false; amount NOT >10000 → second OR false → skip
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.Standard),
            risk: new RiskProfile(61),
            geo: new GeoInfo("DE", CountryRisk.Medium, isVpn: false));

        var result = await sut.EvaluatePaymentAsync(_userId, 5000m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task Amount10001_PremiumUser_NoFinanceRole_MediumRisk_HighCountryRisk_ReturnsEscalated()
    {
        // First OR: amount(10001)>5000 AND Premium → false (tier IS Premium)
        // Second OR: amount(10001)>10000 AND no Finance role → true → outer true
        // Inner: risk(61)>60 AND High → Escalate
        // Daily limit raised to 20000 so the limit guard (Node 3) is not triggered
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.Premium),
            account: MakeAccount(dailyLimit: 20_000m),
            risk: new RiskProfile(61),
            geo: new GeoInfo("IR", CountryRisk.High, isVpn: false));

        var result = await sut.EvaluatePaymentAsync(_userId, 10001m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Large payment requires additional approval", result.Reason);
    }

    [Fact]
    public async Task Amount10001_PremiumUser_HasFinanceRole_LowRisk_ReturnsApproved()
    {
        // First OR: Premium → first sub false
        // Second OR: has Finance role → second sub false → outer false → skip block
        // Daily limit raised to 20000 so the limit guard (Node 3) is not triggered
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.Premium, roles: new[] { Role.Finance }),
            account: MakeAccount(dailyLimit: 20_000m),
            risk: new RiskProfile(30),
            geo: new GeoInfo("US", CountryRisk.Low, isVpn: false));

        var result = await sut.EvaluatePaymentAsync(_userId, 10001m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task Amount5001_NonPremiumUser_LowRisk_ReturnsApproved()
    {
        // Outer true (Standard + >5000) but inner: risk(50)<=60 → inner false → skip Escalate → Approve
        var (sut, m) = CreateSut();
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.Standard),
            risk: new RiskProfile(50),
            geo: new GeoInfo("US", CountryRisk.Low, isVpn: false));

        var result = await sut.EvaluatePaymentAsync(_userId, 5001m, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    // ---------------------------------------------------------------------------
    // Happy path – verifies RecordAttemptAsync is called and Approved is returned
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task ValidStandardPayment_RecordsAttemptAndReturnsApproved()
    {
        var (sut, m) = CreateSut();
        const decimal amount = 100m;
        SetupDefaults(m,
            user: MakeUser(tier: UserTier.Standard),
            account: MakeAccount(baseCurrency: "USD", dailyLimit: 10_000m),
            risk: new RiskProfile(10),
            geo: new GeoInfo("US", CountryRisk.Low, isVpn: false),
            flags: Array.Empty<string>(),
            transactionsToday: 0,
            hasOpenChargeback: false);

        var result = await sut.EvaluatePaymentAsync(_userId, amount, BaseCurrency, BaseIp);

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
        m.PaymentRepo.Verify(
            r => r.RecordAttemptAsync(_userId, amount, BaseCurrency, It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
