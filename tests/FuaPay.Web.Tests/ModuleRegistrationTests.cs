using FuaPay.Web.BuildingBlocks.Auditing;
using FuaPay.Web.BuildingBlocks.Domain;
using FuaPay.Web.BuildingBlocks.Notifications;
using FuaPay.Web.Development;
using FuaPay.Web.Modules.Access;
using FuaPay.Web.Modules.Access.Application;
using FuaPay.Web.Modules.Access.Development;
using FuaPay.Web.Modules.Access.Web;
using FuaPay.Web.Modules.Audit;
using FuaPay.Web.Modules.Audit.Application;
using FuaPay.Web.Modules.Credits;
using FuaPay.Web.Modules.Credits.Application;
using FuaPay.Web.Modules.FinancialDocuments;
using FuaPay.Web.Modules.FinancialDocuments.Application;
using FuaPay.Web.Modules.Jobs;
using FuaPay.Web.Modules.Jobs.Application;
using FuaPay.Web.Modules.Notifications;
using FuaPay.Web.Modules.Notifications.Application;
using FuaPay.Web.Modules.Payments;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;
using FuaPay.Web.Modules.Receipts;
using FuaPay.Web.Modules.Receipts.Application;
using FuaPay.Web.Modules.Reporting;
using FuaPay.Web.Modules.Reporting.Application;
using FuaPay.Web.Modules.ServiceUnits;
using FuaPay.Web.Modules.ServiceUnits.Application;

using Microsoft.Extensions.DependencyInjection;

namespace FuaPay.Web.Tests;

public sealed class ModuleRegistrationTests
{
    [Fact]
    public void AddModules_ReturnsSameServiceCollection()
    {
        var services = new ServiceCollection();

        var result = services
            .AddAuditModule()
            .AddAccessModule()
            .AddCreditsModule()
            .AddFinancialDocumentsModule()
            .AddJobsModule()
            .AddServiceUnitsModule()
            .AddPaymentsModule(PaymentProvider.Development)
            .AddReceiptsModule(CreateReceiptConfiguration())
            .AddNotificationsModule()
            .AddReportingModule()
            .AddDevelopmentData(enabled: false);

        Assert.Same(services, result);
    }

    [Fact]
    public void AddReceiptsModule_RegistersCompositionAndRenderer()
    {
        var services = new ServiceCollection();

        services.AddReceiptsModule(CreateReceiptConfiguration());

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(JobPaymentReceiptService));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IReceiptPdfRenderer));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(ReceiptConfiguration));
    }

    [Fact]
    public void AddDevelopmentData_RegistersServicesOnlyWhenEnabled()
    {
        var disabledServices = new ServiceCollection();
        var enabledServices = new ServiceCollection();
        var combinedServices = new ServiceCollection();

        disabledServices.AddDevelopmentData(enabled: false);
        enabledServices.AddDevelopmentData(enabled: true);
        combinedServices
            .AddAccessModule(developmentSignInEnabled: true)
            .AddDevelopmentData(enabled: true);

        Assert.DoesNotContain(
            disabledServices,
            descriptor =>
                descriptor.ServiceType ==
                typeof(DevelopmentDataSeeder));

        Assert.Contains(
            enabledServices,
            descriptor =>
                descriptor.ServiceType ==
                typeof(DevelopmentDataSeeder));

        Assert.Contains(
            enabledServices,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IDevelopmentDataResetter));

        Assert.DoesNotContain(
            disabledServices,
            descriptor =>
                descriptor.ServiceType ==
                typeof(DevelopmentSignInService));

        Assert.Contains(
            enabledServices,
            descriptor =>
                descriptor.ServiceType ==
                typeof(DevelopmentSignInService));

        Assert.Single(
            combinedServices,
            descriptor =>
                descriptor.ServiceType ==
                typeof(DevelopmentSignInService));
    }

    [Fact]
    public void AddAccessModule_RegistersDevelopmentSignInOnlyWhenEnabled()
    {
        var disabledServices = new ServiceCollection();
        var enabledServices = new ServiceCollection();

        disabledServices.AddAccessModule();
        enabledServices.AddAccessModule(
            developmentSignInEnabled: true);

        Assert.DoesNotContain(
            disabledServices,
            descriptor =>
                descriptor.ServiceType ==
                typeof(DevelopmentSignInService));

        Assert.Contains(
            enabledServices,
            descriptor =>
                descriptor.ServiceType ==
                typeof(DevelopmentSignInService));
    }


    [Fact]
    public void AddJobsModule_RegistersQueriesRepositoryAndNumberAllocator()
    {
        var services = new ServiceCollection();

        services.AddJobsModule();

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IJobQueries));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IJobRepository));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IJobNumberAllocator));
    }

    [Fact]
    public void AddServiceUnitsModule_RegistersQueriesAndRepositories()
    {
        var services = new ServiceCollection();

        services.AddServiceUnitsModule();

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IServiceUnitQueries));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IServiceUnitRepository));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IRequesterServiceUnitAssignmentRepository));
    }

    [Fact]
    public void AddCreditsModule_RegistersCreditServicesAndRepositories()
    {
        var services = new ServiceCollection();

        services.AddCreditsModule();

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(ICreditQueries));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(PrintReservationService));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(IPrintReservationRepository));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(ManualCreditTopUpService));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(IManualCreditTopUpCommandRepository));
    }

    [Fact]
    public void AddFinancialDocumentsModule_RegistersPersistenceAndNumbering()
    {
        var services = new ServiceCollection();

        services.AddFinancialDocumentsModule();

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(IFinancialDocumentRepository));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(IFinancialDocumentNumberAllocator));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(IFinancialDocumentQueries) &&
                descriptor.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(IFinancialDocumentIssuanceProfile) &&
                descriptor.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(IFinancialDocumentPdfRenderer) &&
                descriptor.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(FinancialDocumentDownloadService) &&
                descriptor.Lifetime == ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddAccessModule_RegistersAdministrationAndQueries()
    {
        var services = new ServiceCollection();

        services.AddAccessModule();

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IAccessUserQueries));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IAccessSessionQueries));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(AccessSessionSynchronizer));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(AccessUserAdministrationService));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(ExternalIdentityAdministrationService));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IExternalIdentityLinkRepository));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IAccessAdministrationLock));
    }

    [Fact]
    public void AddPaymentsModule_RegistersPaymentServicesAndQueries()
    {
        var services = new ServiceCollection();

        services.AddPaymentsModule(PaymentProvider.Development);

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IPaymentQueries));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(ISettlementReturnQueries));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IPaymentRepository));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(PaymentCreationService));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(PaymentInitiationService));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IPaymentInitiationRepository));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IPaymentOrderNumberAllocator));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IPaymentProviderInitiator));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(PaymentSettlementService));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IPaymentSettlementService));

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(DevelopmentPaymentService));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(ICardJobSettlementReturnService) &&
                descriptor.ImplementationType ==
                    typeof(UnavailableCardJobSettlementReturnService));

        var availability = Assert.Single(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(DevelopmentPaymentAvailability));
        Assert.False(
            Assert.IsType<DevelopmentPaymentAvailability>(
                availability.ImplementationInstance).IsEnabled);

        var paymentCreationAvailability = Assert.Single(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(PaymentCreationAvailability));
        Assert.False(
            Assert.IsType<PaymentCreationAvailability>(
                paymentCreationAvailability.ImplementationInstance)
                .IsEnabled);
    }

    [Fact]
    public void AddCsobPaymentGateway_DisabledKeepsReadModelWithoutExternalClient()
    {
        var services = new ServiceCollection();
        var configuration = new CsobGatewayConfiguration(
            false,
            CsobGatewayConfiguration.SandboxApiBaseUri,
            string.Empty,
            string.Empty,
            string.Empty,
            new Uri("https://localhost/payments/csob/return"),
            900,
            TimeSpan.FromSeconds(30));

        var result = services.AddCsobPaymentGateway(configuration);

        Assert.Same(services, result);
        var availability = Assert.Single(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(CsobGatewayAvailability));
        Assert.False(
            Assert.IsType<CsobGatewayAvailability>(
                availability.ImplementationInstance).IsEnabled);
        Assert.DoesNotContain(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(ICsobGatewayClient));
        Assert.DoesNotContain(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(ICsobPaymentReconciliationService));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IPaymentReconciliationQueries));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(ICsobPaymentRecoveryRepository));
    }

    [Fact]
    public void AddCsobPaymentGateway_EnabledRegistersProtocolBoundary()
    {
        var services = new ServiceCollection();
        var configuration = new CsobGatewayConfiguration(
            true,
            CsobGatewayConfiguration.SandboxApiBaseUri,
            "M1MIPS0000",
            "unused-private-key",
            "unused-public-key",
            new Uri("https://shop.example.com/payments/csob/return"),
            900,
            TimeSpan.FromSeconds(30));

        services.AddCsobPaymentGateway(configuration);

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(ICsobGatewayClient));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(ICsobVerifiedRefundClient));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(ICsobRefundExecution) &&
                descriptor.ImplementationType == typeof(CsobRefundExecution));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(ICsobGatewaySignature));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(ICsobPaymentReconciliationService));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(ICardJobSettlementReturnService) &&
                descriptor.ImplementationType ==
                    typeof(CsobCardJobSettlementReturnService));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(CsobPaymentReconciliationService));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(TimeProvider));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(ICsobPaymentRecoveryScheduler));
        Assert.DoesNotContain(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IPaymentProviderInitiator));
    }

    [Fact]
    public void PaymentProviderSelection_DevelopmentResolvesExactlyOneDevelopmentInitiator()
    {
        var services = new ServiceCollection();
        services.AddPaymentsModule(
            PaymentProvider.Development,
            developmentPaymentUiEnabled: true);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var initiator = scope.ServiceProvider
            .GetRequiredService<IPaymentProviderInitiator>();

        Assert.IsType<DevelopmentPaymentProviderInitiator>(initiator);
        Assert.Single(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IPaymentProviderInitiator));
    }

    [Fact]
    public void PaymentProviderSelection_NoneResolvesExactlyOneUnavailableInitiator()
    {
        var services = new ServiceCollection();
        services.AddPaymentsModule(activeProvider: null);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var initiator = scope.ServiceProvider
            .GetRequiredService<IPaymentProviderInitiator>();

        Assert.Throws<PaymentProviderUnavailableException>(
            initiator.EnsureAvailable);
        Assert.False(
            scope.ServiceProvider
                .GetRequiredService<PaymentCreationAvailability>()
                .IsEnabled);
        Assert.False(
            scope.ServiceProvider
                .GetRequiredService<DevelopmentPaymentAvailability>()
                .IsEnabled);
        Assert.IsNotType<DevelopmentPaymentProviderInitiator>(initiator);
        Assert.Single(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IPaymentProviderInitiator));
    }

    [Fact]
    public async Task UnavailablePaymentProviderInitiator_AllOperationsFailClosedWithoutExposingProvider()
    {
        var services = new ServiceCollection();
        services.AddPaymentsModule(activeProvider: null);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var initiator = Assert.IsType<UnavailablePaymentProviderInitiator>(
            scope.ServiceProvider
                .GetRequiredService<IPaymentProviderInitiator>());
        var request = new PaymentProviderInitializationRequest(
            Guid.NewGuid(),
            PaymentProvider.Csob,
            1,
            Guid.NewGuid(),
            PaymentPurposeType.CreditTopUp,
            jobId: null,
            new Money(50_000));
        var candidate = new PaymentProviderInitializationResult(
            PaymentProvider.Csob,
            "pay1234567890",
            new Uri("https://gateway.example/pay/process"));

        Assert.Throws<PaymentProviderUnavailableException>(
            () => _ = initiator.Provider);
        Assert.Throws<PaymentProviderUnavailableException>(
            initiator.EnsureAvailable);
        await Assert.ThrowsAsync<PaymentProviderUnavailableException>(
            () => initiator.InitializeAsync(request));
        await Assert.ThrowsAsync<PaymentProviderUnavailableException>(
            () => initiator.VerifyAsync(candidate));
        Assert.Null(
            initiator.ResolveTrustedProcessUri(
                PaymentProvider.Csob,
                candidate.ProviderReference,
                candidate.ProcessUri?.AbsoluteUri));
    }

    [Fact]
    public void PaymentProviderSelection_CsobResolvesExactlyOneCsobInitiator()
    {
        var services = new ServiceCollection();
        var configuration = CreateEnabledCsobConfiguration();
        services.AddLogging();
        services.AddPaymentsModule(PaymentProvider.Csob);
        services.AddCsobPaymentGateway(
            configuration,
            activateProviderInitiator: true);
        services.AddScoped<ICsobGatewayClient, StubCsobGatewayClient>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var initiator = scope.ServiceProvider
            .GetRequiredService<IPaymentProviderInitiator>();

        Assert.IsType<CsobPaymentProviderInitiator>(initiator);
        Assert.False(
            scope.ServiceProvider
                .GetRequiredService<DevelopmentPaymentAvailability>()
                .IsEnabled);
        Assert.True(
            scope.ServiceProvider
                .GetRequiredService<PaymentCreationAvailability>()
                .IsEnabled);
        Assert.Single(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(IPaymentProviderInitiator));
    }

    [Fact]
    public void PaymentProviderSelection_ConflictingRegistrationsFailImmediately()
    {
        var services = new ServiceCollection();
        services.AddPaymentsModule(PaymentProvider.Development);

        Assert.Throws<InvalidOperationException>(
            () => services.AddCsobPaymentGateway(
                CreateEnabledCsobConfiguration(),
                activateProviderInitiator: true));
    }

    [Fact]
    public void PaymentProviderSelection_ReverseConflictingRegistrationsFailImmediately()
    {
        var services = new ServiceCollection();
        services.AddCsobPaymentGateway(
            CreateEnabledCsobConfiguration(),
            activateProviderInitiator: true);

        Assert.Throws<InvalidOperationException>(
            () => services.AddPaymentsModule(
                PaymentProvider.Development));
    }

    private static CsobGatewayConfiguration CreateEnabledCsobConfiguration() =>
        new(
            true,
            CsobGatewayConfiguration.SandboxApiBaseUri,
            "M1MIPS0000",
            "unused-private-key",
            "unused-public-key",
            new Uri("https://shop.example.com/payments/csob/return"),
            900,
            TimeSpan.FromSeconds(30));

    private sealed class StubCsobGatewayClient : ICsobGatewayClient
    {
        public Task<CsobEchoResult> EchoAsync(
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobEchoResult> EchoPostAsync(
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobPaymentInitResult> InitializeAsync(
            CsobPaymentInit payment,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobPaymentStatusResult> GetStatusAsync(
            string payId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobPaymentReverseResult> ReverseAsync(
            string payId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobPaymentRefundResult> RefundAsync(
            string payId,
            long? amountMinorUnits = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void AddCsobPaymentGateway_EnabledReconciliationRegistersWorker()
    {
        var services = new ServiceCollection();
        var configuration = new CsobGatewayConfiguration(
            true,
            CsobGatewayConfiguration.SandboxApiBaseUri,
            "M1MIPS0000",
            "unused-private-key",
            "unused-public-key",
            new Uri("https://shop.example.com/payments/csob/return"),
            900,
            TimeSpan.FromSeconds(30));
        var reconciliation = new CsobReconciliationConfiguration(
            Enabled: true,
            PollInterval: TimeSpan.FromSeconds(15),
            PendingMinimumAge: TimeSpan.FromSeconds(15),
            LeaseDuration: TimeSpan.FromMinutes(3),
            BaseBackoff: TimeSpan.FromSeconds(15),
            MaximumBackoff: TimeSpan.FromMinutes(3),
            MaximumAttempts: 12,
            BatchSize: 20);

        services.AddCsobPaymentGateway(configuration, reconciliation);

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(CsobPaymentRecoveryProcessor));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                    typeof(CsobPaymentReconciliationHealth));
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                descriptor.ImplementationType ==
                typeof(CsobPaymentReconciliationWorker));
    }

    [Fact]
    public void AddReportingModule_RegistersCsvExportService()
    {
        var services = new ServiceCollection();

        services.AddReportingModule();

        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType ==
                typeof(AdministrationCsvExportService));
    }

    [Fact]
    public void AddAuditModule_RegistersTrailAndQueries()
    {
        var services = new ServiceCollection();

        services.AddAuditModule();

        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(IAuditTrail));
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(IAuditQueries));
    }

    [Fact]
    public void AddNotificationsModule_RegistersOutboxAndQueries()
    {
        var services = new ServiceCollection();

        services.AddNotificationsModule();

        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(INotificationOutbox));
        Assert.Contains(
            services,
            descriptor => descriptor.ServiceType == typeof(INotificationQueries));
    }

    private static ReceiptConfiguration CreateReceiptConfiguration() =>
        new(
            Enabled: false,
            PreviewMode: true,
            Issuer: new ReceiptIssuerConfiguration(
                "Technická univerzita v Liberci",
                "Fakulta umění a architektury",
                "Studentská 1402/2",
                "461 17 Liberec 1",
                "Česká republika",
                "00000000",
                "CZ00000000",
                "fua@tul.cz"),
            VatRatePercent: 21,
            LogoPath: "unused.png",
            RegularFontPath: null,
            BoldFontPath: null);

}
