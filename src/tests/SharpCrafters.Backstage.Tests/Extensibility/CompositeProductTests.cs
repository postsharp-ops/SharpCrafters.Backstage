// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using Metalama.Backstage;
using PostSharp.Backstage;
using SharpCrafters.Backstage.Application;
using SharpCrafters.Backstage.Application.Composite;
using SharpCrafters.Backstage.Configuration;
using SharpCrafters.Backstage.Configuration.Registry;
using SharpCrafters.Backstage.Diagnostics;
using SharpCrafters.Backstage.Extensibility;
using SharpCrafters.Backstage.Infrastructure;
using SharpCrafters.Backstage.Licensing;
using SharpCrafters.Backstage.Licensing.Audit;
using SharpCrafters.Backstage.Licensing.Consumption;
using SharpCrafters.Backstage.Licensing.Consumption.Requirements;
using SharpCrafters.Backstage.Licensing.Consumption.Sources;
using SharpCrafters.Backstage.Licensing.Registration;
using SharpCrafters.Backstage.ProcessClassification;
using SharpCrafters.Backstage.Telemetry;
using SharpCrafters.Backstage.Testing;
using SharpCrafters.Backstage.Tools;
using SharpCrafters.Backstage.UserInterface;
using SharpCrafters.Backstage.UserInterface.Rss;
using SharpCrafters.Backstage.UserInterface.Toasts;
using SharpCrafters.Backstage.Vsx;
using SharpCrafters.Backstage.Welcome;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;

namespace SharpCrafters.Backstage.Tests.Extensibility;

/// <summary>
/// Tests the composite product that the Visual Studio extension uses to host Metalama and PostSharp in one process.
/// </summary>
/// <remarks>
/// Every test builds the service provider with <see cref="RegisterServiceExtensions.AddBackstageServices"/>, as the
/// extension does, and then replaces the services that touch the machine. The outer provider shares these substitutes
/// with the inner provider of PostSharp, so one <see cref="TestFileSystem"/> holds the configuration files of Metalama
/// and one <see cref="TestRegistryService"/> holds the registry keys of PostSharp.
/// </remarks>
public sealed class CompositeProductTests : IDisposable
{
    private readonly ITestOutputHelper _logger;
    private readonly TestLicenseKeyProvider _licenseKeys = new();
    private readonly TestRegistryService _registry = new();

    // PostSharp detects the unattended mode with its own detector, which reads the machine unless this variable is set.
    private readonly TestEnvironmentVariableProvider _environment = new() { Environment = { ["POSTSHARP_FORCE_ATTENDED"] = "true" } };
    private readonly List<IDisposable> _serviceProviders = [];

    public CompositeProductTests( ITestOutputHelper logger )
    {
        this._logger = logger;
    }

    public void Dispose()
    {
        foreach ( var serviceProvider in this._serviceProviders )
        {
            serviceProvider.Dispose();
        }
    }

    private IServiceProvider CreateServiceProvider( bool addUserInterface = false, bool isLongRunningProcess = false )
    {
        var applicationInfo = new TestApplicationInfo( "Test", false, "2027.0.1", DateTime.Today )
        {
            IsLongRunningProcess = isLongRunningProcess, IsTelemetryEnabled = true
        };

        var product = VsxProduct.Instance;

        var options = new BackstageInitializationOptions( applicationInfo, product )
        {
            AddLicensing = true,
            AddSupportServices = true,
            AddUserInterface = addUserInterface,
            DetectToastNotifications = addUserInterface,
            OpenWelcomePage = addUserInterface,
            AddRssClient = addUserInterface,
            LicensingOptions = new LicensingInitializationOptions { UseTestAuthority = true, IgnoredLicenseSources = LicenseSourceKind.Unattended },
            AutoUploadTelemetry = false
        };

        var builder = new SimpleServiceProviderBuilder();
        builder.AddBackstageServices( options );

        // The substitutes are registered after the standard services, so that they replace them.
        var loggerFactory = new TestLoggerFactory( this._logger );
        builder.AddService( typeof(EarlyLoggerFactory), new EarlyLoggerFactory( loggerFactory ) );
        builder.AddService( typeof(ILoggerFactory), loggerFactory );
        builder.AddService( typeof(IDateTimeProvider), new TestDateTimeProvider() );
        builder.AddService( typeof(IFileSystem), serviceProvider => new TestFileSystem( serviceProvider ) );
        builder.AddService( typeof(IRegistryService), this._registry );
        builder.AddService( typeof(IHttpClientFactory), serviceProvider => new TestHttpClientFactory( serviceProvider ) );
        builder.AddService( typeof(IMachineIdProvider), new TestMachineIdProvider() );
        builder.AddService( typeof(IUserIdentityProvider), new TestUserIdentityProvider() );
        builder.AddService( typeof(IEnvironmentVariableProvider), this._environment );
        builder.AddService( typeof(IUserDeviceDetectionService), new TestUserDeviceDetectionService { IsInteractiveDevice = true } );
        builder.AddService( typeof(IUnattendedProcessDetector), new TestUnattendedProcessDetector() );

        if ( addUserInterface )
        {
            builder.AddService( typeof(IUserInterfaceService), serviceProvider => new TestUserInterfaceService( serviceProvider ) );
        }

        var serviceProvider = builder.ServiceProvider;
        this._serviceProviders.Add( (IDisposable) serviceProvider );

        return serviceProvider;
    }

    private static CompositeProductMembers GetProducts( IServiceProvider serviceProvider )
        => serviceProvider.GetRequiredBackstageService<CompositeProductMembers>();

    private static IEnumerable<string> GetRegisteredLicenseStrings( CompositeProductMember member )
        => member.LicenseRegistrationService.RegisteredLicenses.Select( l => l.LicenseString );

    /// <summary>
    /// Tests that each product keeps its own configuration store. Metalama reads its licenses from its files and
    /// PostSharp from the registry, so a license that the extension wrote to the wrong store would be invisible to
    /// the build of the product that needs it.
    /// </summary>
    /// <remarks>
    /// Away from Windows, PostSharp keeps its configuration in files too, in a directory of its own, so the stores are
    /// still separate but no registry is written.
    /// </remarks>
    [Fact]
    public async Task EachProductKeepsItsOwnStore()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );

        var metalamaConfiguration = products.Members[0].ServiceProvider.GetRequiredBackstageService<IConfigurationManager>();
        var postSharpConfiguration = products.Members[1].ServiceProvider.GetRequiredBackstageService<IConfigurationManager>();
        var isWindows = RuntimeInformation.IsOSPlatform( OSPlatform.Windows );

        Assert.Same( serviceProvider.GetRequiredBackstageService<IConfigurationManager>(), metalamaConfiguration );
        Assert.NotSame( metalamaConfiguration, postSharpConfiguration );

        if ( isWindows )
        {
            Assert.IsType<RegistryConfigurationManager>( postSharpConfiguration );
        }

        var registryWritesBefore = this._registry.WriteCount;

        var registrationService = serviceProvider.GetRequiredBackstageService<ILicenseRegistrationService>();
        Assert.True( (await registrationService.RegisterLicenseAsync( this._licenseKeys.MetalamaProfessionalBusiness )).IsSuccess );

        // A Metalama key is written to the files of Metalama, not to the registry.
        Assert.Equal( registryWritesBefore, this._registry.WriteCount );

        Assert.True( (await registrationService.RegisterLicenseAsync( this._licenseKeys.PostSharpCaching )).IsSuccess );

        // A PostSharp key is written to the store of PostSharp, which is the registry on Windows.
        Assert.Equal( isWindows, this._registry.WriteCount > registryWritesBefore );
        Assert.Equal( [this._licenseKeys.MetalamaProfessionalBusiness], GetRegisteredLicenseStrings( products.Members[0] ) );
        Assert.Equal( [this._licenseKeys.PostSharpCaching], GetRegisteredLicenseStrings( products.Members[1] ) );
    }

    /// <summary>
    /// Tests that the composite service reports the licenses and the editions of every product. The license page of
    /// the extension lists what the user holds, and a license registered by PostSharp would otherwise be missing from it.
    /// </summary>
    [Fact]
    public async Task LicensesAndEditionsAreTheUnionOfTheProducts()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );

        // Registered by each product directly, as the build of each product would.
        Assert.True( (await products.Members[0].LicenseRegistrationService.RegisterLicenseAsync( this._licenseKeys.MetalamaProfessionalBusiness )).IsSuccess );
        Assert.True( (await products.Members[1].LicenseRegistrationService.RegisterLicenseAsync( this._licenseKeys.PostSharpCaching )).IsSuccess );

        var registrationService = serviceProvider.GetRequiredBackstageService<ILicenseRegistrationService>();

        Assert.Equal(
            new[] { this._licenseKeys.MetalamaProfessionalBusiness, this._licenseKeys.PostSharpCaching }.OrderBy( s => s ),
            registrationService.RegisteredLicenses.Select( l => l.LicenseString ).OrderBy( s => s ) );

        var availableEditions = registrationService.AvailableEditions;
        Assert.Contains( availableEditions, e => MetalamaProduct.LicenseProductCatalog.SelfRegisteredEditions.Contains( e ) );
        Assert.Contains( availableEditions, e => PostSharpProduct.LicenseProductCatalog.SelfRegisteredEditions.Contains( e ) );

        // The catalog of the outer provider is that of the primary product, so that every service of the outer provider
        // sees the same catalog. The union is provided by the composite services.
        Assert.Same( MetalamaProduct.LicenseProductCatalog, serviceProvider.GetRequiredBackstageService<ILicenseProductCatalog>() );
    }

    /// <summary>
    /// Tests that a license reports whether it is free as the family that reads it decides. The free edition of
    /// PostSharp is a PostSharp Ultimate key of the Community type, which Metalama would take for a paid key, and the
    /// extension would then warn the user that a subscription they never bought is about to expire.
    /// </summary>
    [Fact]
    public async Task AFreeLicenseOfAnotherProductIsReportedAsFree()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );

        Assert.True( (await products.Members[1].LicenseRegistrationService.RegisterLicenseAsync( this._licenseKeys.PostSharpEssentials )).IsSuccess );

        var license = Assert.Single( serviceProvider.GetRequiredBackstageService<ILicenseRegistrationService>().RegisteredLicenses );
        Assert.True( license.IsFree );
        Assert.False( MetalamaProduct.LicenseProductCatalog.IsFreeLicense( license.Product, license.LicenseType ) );
    }

    /// <summary>
    /// Tests where a license key is stored. A key goes to every product that accepts it, so that the build of each of
    /// them, which reads only its own store, finds it: registering a PostSharp Ultimate key also makes Metalama
    /// eligible. The key is still listed once.
    /// </summary>
    [Theory]
    [InlineData( nameof(TestLicenseKeyProvider.MetalamaProfessionalBusiness), "0" )]
    [InlineData( nameof(TestLicenseKeyProvider.PostSharpCaching), "1" )]
    [InlineData( nameof(TestLicenseKeyProvider.PostSharpUltimate), "0,1" )]
    [InlineData( nameof(TestLicenseKeyProvider.PostSharpFramework), "0,1" )]
    public async Task ALicenseKeyIsStoredByEveryProductThatAcceptsIt( string licenseKeyName, string expectedProductIndexes )
    {
        var expectedIndexes = expectedProductIndexes.Split( ',' ).Select( int.Parse ).ToList();
        var licenseKey = (string) typeof(TestLicenseKeyProvider).GetProperty( licenseKeyName )!.GetValue( this._licenseKeys )!;

        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );
        var registrationService = serviceProvider.GetRequiredBackstageService<ILicenseRegistrationService>();

        Assert.True( (await registrationService.ValidateLicenseKeyAsync( licenseKey )).IsSuccess );
        Assert.Empty( registrationService.RegisteredLicenses );

        var result = await registrationService.RegisterLicenseAsync( licenseKey );
        Assert.True( result.IsSuccess, result.IsSuccess ? null : result.ErrorMessage );

        Assert.Equal( [licenseKey], registrationService.RegisteredLicenses.Select( l => l.LicenseString ) );

        for ( var i = 0; i < products.Members.Length; i++ )
        {
            if ( expectedIndexes.Contains( i ) )
            {
                Assert.Equal( [licenseKey], GetRegisteredLicenseStrings( products.Members[i] ) );
            }
            else
            {
                Assert.Empty( GetRegisteredLicenseStrings( products.Members[i] ) );
            }
        }

        // Removing the licenses removes them from every store.
        registrationService.RemoveLicenses();
        Assert.Empty( registrationService.RegisteredLicenses );
        Assert.All( products.Members, m => Assert.Empty( GetRegisteredLicenseStrings( m ) ) );
    }

    /// <summary>
    /// Tests that removing one license key leaves the keys of the other products alone. Metalama holds a Metalama
    /// Community key and PostSharp a PostSharp Ultimate key, as when each was registered by its own tools, and the
    /// extension lists both: removing the first must keep the second.
    /// </summary>
    [Fact]
    public async Task RemovingALicenseKeyLeavesTheKeysOfTheOtherProducts()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );
        var registrationService = serviceProvider.GetRequiredBackstageService<ILicenseRegistrationService>();

        Assert.True( (await products.Members[0].LicenseRegistrationService.RegisterLicenseAsync( this._licenseKeys.MetalamaCommunity )).IsSuccess );
        Assert.True( (await products.Members[1].LicenseRegistrationService.RegisterLicenseAsync( this._licenseKeys.PostSharpUltimate )).IsSuccess );
        Assert.Equal( 2, registrationService.RegisteredLicenses.Count() );

        registrationService.RemoveLicense( this._licenseKeys.MetalamaCommunity );

        Assert.Equal( [this._licenseKeys.PostSharpUltimate], registrationService.RegisteredLicenses.Select( l => l.LicenseString ) );
        Assert.Empty( GetRegisteredLicenseStrings( products.Members[0] ) );
        Assert.Equal( [this._licenseKeys.PostSharpUltimate], GetRegisteredLicenseStrings( products.Members[1] ) );
    }

    /// <summary>
    /// Tests that removing a license key that several products hold removes it from the store of each of them, since
    /// the extension lists it once.
    /// </summary>
    [Fact]
    public async Task RemovingALicenseKeyHeldBySeveralProductsRemovesItFromEveryStore()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );
        var registrationService = serviceProvider.GetRequiredBackstageService<ILicenseRegistrationService>();

        Assert.True( (await registrationService.RegisterLicenseAsync( this._licenseKeys.PostSharpUltimate )).IsSuccess );
        Assert.All( products.Members, m => Assert.Equal( [this._licenseKeys.PostSharpUltimate], GetRegisteredLicenseStrings( m ) ) );

        registrationService.RemoveLicense( this._licenseKeys.PostSharpUltimate );

        Assert.Empty( registrationService.RegisteredLicenses );
        Assert.All( products.Members, m => Assert.Empty( GetRegisteredLicenseStrings( m ) ) );
    }

    /// <summary>
    /// Tests that a license key held by several products is consumed by the product to which it is native, whatever the
    /// requirement, so that it is audited once, by that product, and that the consumer lists it once.
    /// </summary>
    [Fact]
    public async Task AKeyHeldBySeveralProductsIsConsumedByItsNativeProduct()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );

        Assert.True( (await serviceProvider.GetRequiredBackstageService<ILicenseRegistrationService>().RegisterLicenseAsync( this._licenseKeys.PostSharpUltimate )).IsSuccess );
        Assert.All( products.Members, m => Assert.Equal( [this._licenseKeys.PostSharpUltimate], GetRegisteredLicenseStrings( m ) ) );

        var consumer = await serviceProvider.GetRequiredBackstageService<ILicenseConsumptionService>().CreateConsumerAsync();

        Assert.Single( consumer.Licenses );

        // The requirement of the tooling, which Metalama, the primary product, could satisfy with the same key.
        Assert.True( consumer.TryConsume( new ToolingLicenseRequirement( MetalamaProduct.Profile ), showsToastNotification: false ) );

        // The audit is recorded in the store of the product that consumed the key, by a background task.
        await serviceProvider.GetRequiredBackstageService<BackstageBackgroundTasksService>().WhenNoPendingTaskAsync();
        Assert.False( HasAuditedLicense( products.Members[0] ) );
        Assert.True( HasAuditedLicense( products.Members[1] ) );

        static bool HasAuditedLicense( CompositeProductMember member )
            => member.ServiceProvider.GetRequiredBackstageService<IConfigurationManager>().Get<LicenseAuditConfiguration>() is var audit
               && (audit.LastAuditTimesByLong.Count > 0 || audit.LastAuditTimesByString is { Count: > 0 });
    }

    /// <summary>
    /// Tests that a license of either product unlocks the tooling of the extension. A user who bought PostSharp
    /// Ultimate registered it with PostSharp, in the registry, and the extension must not ask them for a Metalama key.
    /// </summary>
    [Fact]
    public async Task ALicenseOfAnyProductSatisfiesTheRequirement()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );

        Assert.True( (await products.Members[1].LicenseRegistrationService.RegisterLicenseAsync( this._licenseKeys.PostSharpUltimate )).IsSuccess );

        var requirement = new ToolingLicenseRequirement( MetalamaProduct.Profile );

        // Metalama alone does not see the key, which is in the store of PostSharp.
        var metalamaConsumer = await products.Members[0].LicenseConsumptionService.CreateConsumerAsync();
        Assert.False( metalamaConsumer.TryConsume( requirement, showsToastNotification: false ) );

        var messages = new List<LicensingMessage>();
        var consumer = await serviceProvider.GetRequiredBackstageService<ILicenseConsumptionService>().CreateConsumerAsync();

        Assert.True( consumer.TryConsume( requirement, messages.Add, showsToastNotification: false ) );
        Assert.Empty( messages );
        Assert.Contains( consumer.Licenses, l => l.LicenseProduct == LicenseProduct.PostSharpUltimate );
    }

    /// <summary>
    /// Tests the message of a requirement that no product satisfies. The user is told once, and not once per product.
    /// </summary>
    [Fact]
    public async Task ARequirementThatNoProductSatisfiesIsReportedOnce()
    {
        var serviceProvider = this.CreateServiceProvider();

        var messages = new List<LicensingMessage>();
        var consumer = await serviceProvider.GetRequiredBackstageService<ILicenseConsumptionService>().CreateConsumerAsync();

        Assert.False( consumer.TryConsume( new ToolingLicenseRequirement( MetalamaProduct.Profile ), messages.Add, showsToastNotification: false ) );
        Assert.Single( messages );
        Assert.Equal( LicensingMessageKind.NoLicense, messages[0].Kind );
    }

    /// <summary>
    /// Tests the message of a requirement that no product satisfies while a product holds a license. The user holds a
    /// license that is not enough, and being told that they hold none would send them looking for a key they have
    /// already registered.
    /// </summary>
    [Fact]
    public async Task AFailureNamesTheLicensesOfEveryProduct()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );

        // PostSharp Caching does not license the tooling, and Metalama holds nothing.
        Assert.True( (await products.Members[1].LicenseRegistrationService.RegisterLicenseAsync( this._licenseKeys.PostSharpCaching )).IsSuccess );

        var messages = new List<LicensingMessage>();
        var consumer = await serviceProvider.GetRequiredBackstageService<ILicenseConsumptionService>().CreateConsumerAsync();

        Assert.False( consumer.TryConsume( new ToolingLicenseRequirement( MetalamaProduct.Profile ), messages.Add, showsToastNotification: false ) );
        var message = Assert.Single( messages );
        Assert.Equal( LicensingMessageKind.RequirementNotSatisfied, message.Kind );
        Assert.Contains( "PostSharp Caching", message.Text, StringComparison.Ordinal );
    }

    /// <summary>
    /// Tests that a license key of the project is given only to the product that owns it. Another product would report
    /// that the key belongs to another product family, and the build would show a warning about a key that works.
    /// </summary>
    [Fact]
    public async Task AProjectLicenseKeyIsReportedOnlyByItsProduct()
    {
        var serviceProvider = this.CreateServiceProvider();

        var messages = new List<LicensingMessage>();

        var consumer = await serviceProvider.GetRequiredBackstageService<ILicenseConsumptionService>()
            .CreateConsumerAsync( new LicenseConsumptionOptions { ProjectLicenseKey = this._licenseKeys.MetalamaProfessionalBusiness }, messages.Add );

        Assert.True( consumer.TryConsume( new ToolingLicenseRequirement( MetalamaProduct.Profile ), messages.Add, showsToastNotification: false ) );
        Assert.Empty( messages );
    }

    /// <summary>
    /// Tests that a pasted license key goes to the same product as the key itself. A key copied from an e-mail often
    /// carries line breaks or quotes, and a PostSharp key read as garbage would go to Metalama, which would then store
    /// it where PostSharp never reads. The key is a PostSharp Caching key, which Metalama does not accept.
    /// </summary>
    [Fact]
    public async Task APastedLicenseKeyIsStoredByItsProduct()
    {
        var serviceProvider = this.CreateServiceProvider();
        var products = GetProducts( serviceProvider );
        var licenseKey = this._licenseKeys.PostSharpCaching;

        var result = await serviceProvider.GetRequiredBackstageService<ILicenseRegistrationService>()
            .RegisterLicenseAsync( "\"" + licenseKey.Insert( 10, Environment.NewLine ) + "\" " );

        Assert.True( result.IsSuccess, result.IsSuccess ? null : result.ErrorMessage );
        Assert.Empty( GetRegisteredLicenseStrings( products.Members[0] ) );
        Assert.Single( GetRegisteredLicenseStrings( products.Members[1] ) );
    }

    /// <summary>
    /// Tests that a usage session, which turns an unset consent into a consent without asking the user, does not
    /// change the refusal of another product. A user who refused telemetry in PostSharp must not find it enabled because
    /// they opened Visual Studio.
    /// </summary>
    [Fact]
    public void AnAutomaticConsentDoesNotOverrideTheRefusalOfAnotherProduct()
    {
        var serviceProvider = this.CreateServiceProvider().InitializeBackstageServices();
        var products = GetProducts( serviceProvider );

        products.Members[1].TelemetryConfigurationService.SetConsent( TelemetryScenario.Usage, TelemetryConsent.No );

        var telemetryConfigurationService = serviceProvider.GetRequiredBackstageService<ITelemetryConfigurationService>();
        Assert.True( telemetryConfigurationService.CompareExchangeConsent( TelemetryScenario.Usage, TelemetryConsent.Yes, TelemetryConsent.Default ) );

        Assert.Equal( TelemetryConsent.Yes, GetUsageConsent( products.Members[0] ) );
        Assert.Equal( TelemetryConsent.No, GetUsageConsent( products.Members[1] ) );

        static TelemetryConsent GetUsageConsent( CompositeProductMember member )
            => member.ServiceProvider.GetRequiredBackstageService<IConfigurationManager>().Get<TelemetryConfiguration>().UsageConsent;
    }

    /// <summary>
    /// Tests that the opt-out environment variable of the primary product wins over the consent of another product.
    /// The outer pipeline is that of the primary product, and a user who set the variable expects it to report nothing.
    /// </summary>
    [Fact]
    public void TheProcessLevelOptOutOfThePrimaryProductWins()
    {
        this._environment.Environment["METALAMA_TELEMETRY_OPT_OUT"] = "true";

        var serviceProvider = this.CreateServiceProvider().InitializeBackstageServices();
        var products = GetProducts( serviceProvider );

        products.Members[1].TelemetryConfigurationService.SetConsent( TelemetryScenario.Exception, TelemetryConsent.Yes );
        Assert.Equal( TelemetryConsent.Yes, products.Members[1].TelemetryConfigurationService.GetEffectiveConsent( TelemetryScenario.Exception ) );

        var (consent, reason) = serviceProvider.GetRequiredBackstageService<ITelemetryConfigurationService>()
            .GetEffectiveConsentAndReason( TelemetryScenario.Exception );

        Assert.Equal( TelemetryConsent.No, consent );
        Assert.Equal( TelemetryDisabledReason.EnvironmentVariableOptOut, reason );
    }

    /// <summary>
    /// Tests that an inner service provider is usable as soon as it exists. Its license audit reads the telemetry
    /// configuration directly, without going through the composite service, and an uninitialized configuration would
    /// throw instead of queuing the audit.
    /// </summary>
    [Fact]
    public void TheServicesOfAnInnerProviderAreInitialized()
    {
        var serviceProvider = this.CreateServiceProvider().InitializeBackstageServices();
        var inner = GetProducts( serviceProvider ).Members[1].ServiceProvider;

        _ = inner.GetRequiredBackstageService<ITelemetryConfigurationService>().GetEffectiveConsent( TelemetryScenario.Usage );
        _ = inner.GetRequiredBackstageService<IUnattendedProcessDetector>().IsCurrentProcessUnattended;
    }

    /// <summary>
    /// Tests that the one telemetry switch of the extension applies to both products. A user who turns telemetry off in
    /// Visual Studio expects PostSharp to stop reporting as well as Metalama.
    /// </summary>
    [Fact]
    public void TheTelemetryConsentIsWrittenToEveryProduct()
    {
        var serviceProvider = this.CreateServiceProvider().InitializeBackstageServices();
        var products = GetProducts( serviceProvider );

        var telemetryConfigurationService = serviceProvider.GetRequiredBackstageService<ITelemetryConfigurationService>();

        telemetryConfigurationService.SetConsent( TelemetryConsent.No );

        foreach ( var product in products.Members )
        {
            var configuration = product.ServiceProvider.GetRequiredBackstageService<IConfigurationManager>().Get<TelemetryConfiguration>();
            Assert.Equal( TelemetryConsent.No, configuration.UsageConsent );
            Assert.Equal( TelemetryConsent.No, configuration.ExceptionConsent );
        }

        telemetryConfigurationService.SetConsent( TelemetryScenario.Usage, TelemetryConsent.Yes );

        foreach ( var product in products.Members )
        {
            var configuration = product.ServiceProvider.GetRequiredBackstageService<IConfigurationManager>().Get<TelemetryConfiguration>();
            Assert.Equal( TelemetryConsent.Yes, configuration.UsageConsent );
            Assert.Equal( TelemetryConsent.No, configuration.ExceptionConsent );
        }
    }

    /// <summary>
    /// Tests that the effective consent is the maximal one over all products. A user who allowed PostSharp to report
    /// has allowed the extension that hosts it to report, even when Metalama is not allowed to.
    /// </summary>
    [Fact]
    public void TheEffectiveConsentIsTheMaximalOneOverAllProducts()
    {
        var serviceProvider = this.CreateServiceProvider().InitializeBackstageServices();
        var products = GetProducts( serviceProvider );
        var telemetryConfigurationService = serviceProvider.GetRequiredBackstageService<ITelemetryConfigurationService>();

        products.Members[0].TelemetryConfigurationService.SetConsent( TelemetryScenario.Exception, TelemetryConsent.No );
        products.Members[1].TelemetryConfigurationService.SetConsent( TelemetryScenario.Exception, TelemetryConsent.Yes );

        Assert.Equal( TelemetryConsent.No, products.Members[0].TelemetryConfigurationService.GetEffectiveConsent( TelemetryScenario.Exception ) );
        Assert.Equal( TelemetryConsent.Yes, products.Members[1].TelemetryConfigurationService.GetEffectiveConsent( TelemetryScenario.Exception ) );
        Assert.Equal( TelemetryConsent.Yes, telemetryConfigurationService.GetEffectiveConsent( TelemetryScenario.Exception ) );

        // Default, which asks the user, is more permissive than No.
        products.Members[1].TelemetryConfigurationService.SetConsent( TelemetryScenario.Exception, TelemetryConsent.Default );
        Assert.Equal( TelemetryConsent.Default, telemetryConfigurationService.GetEffectiveConsent( TelemetryScenario.Exception ) );

        products.Members[1].TelemetryConfigurationService.SetConsent( TelemetryScenario.Exception, TelemetryConsent.No );
        Assert.Equal( TelemetryConsent.No, telemetryConfigurationService.GetEffectiveConsent( TelemetryScenario.Exception ) );
    }

    /// <summary>
    /// Tests that the composite product shows no notification, news or welcome page of its own: the outer provider
    /// detects no notification, runs no RSS client and opens no welcome page although the host asks for them, because
    /// the builds of each product show their own notifications and news, and the extension opens its own welcome page.
    /// It keeps the notification service, for the notifications that the extension raises. The inner provider has no
    /// user interface at all, so nothing is shown twice.
    /// </summary>
    [Fact]
    public void TheCompositeUserInterfaceShowsNoNotificationOrNewsOfItsOwn()
    {
        var serviceProvider = this.CreateServiceProvider( addUserInterface: true );
        var inner = GetProducts( serviceProvider ).Members[1].ServiceProvider;

        Assert.NotNull( serviceProvider.GetBackstageService<IToastNotificationService>() );
        Assert.Null( serviceProvider.GetBackstageService<IToastNotificationDetectionService>() );
        Assert.Null( serviceProvider.GetBackstageService<WelcomePageService>() );
        Assert.Null( serviceProvider.GetBackstageService<IRssClient>() );
        Assert.NotNull( serviceProvider.GetBackstageService<IMiniDumper>() );

        Assert.Null( inner.GetBackstageService<IToastNotificationService>() );
        Assert.Null( inner.GetBackstageService<IToastNotificationDetectionService>() );
        Assert.Null( inner.GetBackstageService<WelcomePageService>() );
        Assert.Null( inner.GetBackstageService<IRssClient>() );
        Assert.Null( inner.GetBackstageService<IUserInterfaceService>() );
        Assert.Null( inner.GetBackstageService<IMiniDumper>() );
    }

    /// <summary>
    /// Tests that the inner provider uses the instances of the outer provider for the services that do not depend on
    /// the product, and its own instances for those that do. Two loggers or two file systems in one process would
    /// compete for the same files; one unattended process detector would make the variable of one product force the
    /// mode of the other.
    /// </summary>
    [Fact]
    public void TheInnerProviderSharesTheProductNeutralServices()
    {
        var serviceProvider = this.CreateServiceProvider();
        var inner = GetProducts( serviceProvider ).Members[1].ServiceProvider;

        Assert.Same( serviceProvider.GetBackstageService<ILoggerFactory>(), inner.GetBackstageService<ILoggerFactory>() );
        Assert.Same( serviceProvider.GetBackstageService<IEventDispatcher>(), inner.GetBackstageService<IEventDispatcher>() );
        Assert.Same( serviceProvider.GetBackstageService<IFileSystem>(), inner.GetBackstageService<IFileSystem>() );

        if ( RuntimeInformation.IsOSPlatform( OSPlatform.Windows ) )
        {
            Assert.Same( this._registry, inner.GetBackstageService<IRegistryService>() );
        }

        // The unattended mode can be forced for each product separately, so each product has its own detector.
        Assert.NotSame( serviceProvider.GetBackstageService<IUnattendedProcessDetector>(), inner.GetBackstageService<IUnattendedProcessDetector>() );

        Assert.Same( PostSharpProduct.Profile, inner.GetRequiredBackstageService<ProductProfile>() );
        Assert.Same( VsxProduct.Profile, serviceProvider.GetRequiredBackstageService<ProductProfile>() );
    }

    /// <summary>
    /// Tests that the inner provider audits the licenses of its product but collects no telemetry. The outer provider
    /// reports the usage and the exceptions of the process under the identity of the extension, while each product
    /// audits its own licenses through its own upload queue and analytics site.
    /// </summary>
    [Fact]
    public void TheInnerProviderAuditsLicensesButCollectsNoTelemetry()
    {
        var serviceProvider = this.CreateServiceProvider();
        var inner = GetProducts( serviceProvider ).Members[1].ServiceProvider;

        Assert.NotNull( serviceProvider.GetBackstageService<ITelemetryService>() );
        Assert.Null( inner.GetBackstageService<ITelemetryService>() );
        Assert.Null( inner.GetBackstageService<IExceptionCapturer>() );
        Assert.Null( inner.GetBackstageService<IExceptionReportManager>() );
        Assert.Null( inner.GetBackstageService<IUsageSessionFactory>() );

        Assert.NotNull( inner.GetBackstageService<ILicenseAuditManager>() );
        Assert.NotSame( serviceProvider.GetBackstageService<ILicenseAuditManager>(), inner.GetBackstageService<ILicenseAuditManager>() );
        Assert.NotSame( serviceProvider.GetBackstageService<ITelemetryUploader>(), inner.GetBackstageService<ITelemetryUploader>() );
        Assert.NotNull( inner.GetBackstageService<MatomoUploader>() );
        Assert.NotNull( inner.GetBackstageService<ITelemetryConfigurationService>() );
    }

    /// <summary>
    /// Tests that the extension is a product of its own for its telemetry, while it keeps the configuration of Metalama.
    /// Usage reported under the name of Metalama would be counted as usage of Metalama.
    /// </summary>
    [Fact]
    public void TheExtensionReportsUnderItsOwnNameAndKeepsTheConfigurationOfMetalama()
    {
        Assert.Equal( "Visual Studio Tools for PostSharp and Metalama", VsxProduct.Instance.Profile.Name );
        Assert.Equal( MetalamaProduct.Profile.DataDirectoryName, VsxProduct.Instance.Profile.DataDirectoryName );
        Assert.Equal( MetalamaProduct.Profile.EnvironmentVariablePrefix, VsxProduct.Instance.Profile.EnvironmentVariablePrefix );
        Assert.Same( MetalamaProduct.LicenseProductCatalog, VsxProduct.Instance.LicenseProductCatalog );
        Assert.NotEqual( MetalamaProduct.TelemetryOptions.AnalyticsUri, VsxProduct.Instance.TelemetryOptions.AnalyticsUri );
        Assert.Equal( MetalamaProduct.TelemetryOptions.UploadUri, VsxProduct.Instance.TelemetryOptions.UploadUri );
    }

    /// <summary>
    /// Tests that the extension has tools of its own and the PostSharp logo. Windows titles a toast notification with the
    /// title of the executable that displays it, and the worker serves the web pages that the notifications open, so the
    /// tools of Metalama would present the notifications of the extension as notifications of Metalama. See
    /// metalama/Metalama.Vsx.Public#51.
    /// </summary>
    [Fact]
    public void TheExtensionHasToolsOfItsOwn()
    {
        Assert.Equal( "SharpCrafters.Backstage.Vsx.Worker", BackstageTool.Worker.GetAssemblyName( VsxProduct.Profile ) );
        Assert.Equal( "SharpCrafters.Backstage.Vsx.Windows", BackstageTool.DesktopWindows.GetAssemblyName( VsxProduct.Profile ) );
        Assert.Equal( "postsharp", VsxProduct.Profile.LogoName );
    }

    /// <summary>
    /// Tests that the tools assembly of the extension embeds the archive of each tool of the extension exactly once, and no
    /// archive of another product, since the extractor requires each archive to be found exactly once.
    /// </summary>
    [Fact]
    public void TheToolsAssemblyOfTheExtensionEmbedsEachOfItsToolsOnce()
    {
        var resourceNames = typeof(SharpCrafters.Backstage.Vsx.Tools.BackstageToolsExtensions).Assembly.GetManifestResourceNames()
            .Where( name => name.EndsWith( ".zip", StringComparison.Ordinal ) )
            .ToList();

        var expectedSuffixes = new[] { BackstageTool.Worker, BackstageTool.DesktopWindows }
            .Select( tool => $".{tool.GetAssemblyName( VsxProduct.Profile )}.zip" )
            .ToList();

        Assert.Equal( expectedSuffixes.Count, resourceNames.Count );

        foreach ( var suffix in expectedSuffixes )
        {
            Assert.Single( resourceNames, name => name.EndsWith( suffix, StringComparison.Ordinal ) );
        }
    }

    /// <summary>
    /// Tests that pausing the notifications, as the setup wizard of the extension does, pauses those of every product,
    /// so that the build of PostSharp does not show a notification while the wizard is open.
    /// </summary>
    [Fact]
    public void PausingTheNotificationsPausesThoseOfEveryProduct()
    {
        var serviceProvider = this.CreateServiceProvider( addUserInterface: true );
        var products = GetProducts( serviceProvider );

        var cookie = serviceProvider.GetRequiredBackstageService<IToastNotificationStatusService>().PauseAll( TimeSpan.FromMinutes( 10 ) );

        Assert.All( products.Members, m => Assert.NotEmpty( GetPauses( m ) ) );

        cookie.Dispose();

        Assert.All( products.Members, m => Assert.Empty( GetPauses( m ) ) );

        static IEnumerable<object> GetPauses( CompositeProductMember member )
            => member.ServiceProvider.GetRequiredBackstageService<IConfigurationManager>().Get<ToastNotificationsConfiguration>().Pauses.Cast<object>();
    }

    /// <summary>
    /// Tests that muting a kind of notification in the extension mutes it for every product. The setup wizard of the
    /// extension mutes <see cref="ToastNotificationKinds.RequiresLicense"/> when the user tells that the license key is in
    /// the source code, and the build of every product must then stop asking for a license.
    /// </summary>
    [Fact]
    public void MutingANotificationKindMutesItForEveryProduct()
    {
        var serviceProvider = this.CreateServiceProvider( addUserInterface: true );
        var products = GetProducts( serviceProvider );
        var statusService = serviceProvider.GetRequiredBackstageService<IToastNotificationStatusService>();

        Assert.False( statusService.IsMuted( ToastNotificationKinds.RequiresLicense ) );

        statusService.Mute( ToastNotificationKinds.RequiresLicense );

        Assert.True( statusService.IsMuted( ToastNotificationKinds.RequiresLicense ) );
        Assert.All( products.Members, m => Assert.True( new ToastNotificationStatusService( m.ServiceProvider ).IsMuted( ToastNotificationKinds.RequiresLicense ) ) );
    }

    /// <summary>
    /// Tests that the installation status of the extension is kept once for all products, and also written to the
    /// configuration store of every product, where earlier versions of the products read it. Without the legacy
    /// writes, a build that uses an earlier version of PostSharp would recommend installing the extension that is
    /// already installed.
    /// </summary>
    [PlatformFact( TestPlatforms.Windows )]
    public void TheExtensionStatusIsWrittenForAllProducts()
    {
        var serviceProvider = this.CreateServiceProvider( addUserInterface: true );
        var products = GetProducts( serviceProvider );

        serviceProvider.GetRequiredBackstageService<IIdeExtensionStatusService>().IsVisualStudioExtensionInstalled = true;

        using ( var key = this._registry.OpenKey( RegistryHiveKind.CurrentUser, IdeExtensionStatusService.KeyPath ) )
        {
            Assert.Equal( 1, key?.GetValue( IdeExtensionStatusService.VisualStudioValueName ) );
        }

        foreach ( var member in products.Members )
        {
            Assert.True(
                member.ServiceProvider.GetRequiredBackstageService<IConfigurationManager>()
                    .Get<IdeExtensionsStatusConfiguration>()
                    .IsVisualStudioExtensionInstalled );
        }
    }

    /// <summary>
    /// Tests that the status written by an earlier version of the extension, in the configuration store of one
    /// product only, is read until the shared status is written, and that the shared status then wins.
    /// </summary>
    [PlatformFact( TestPlatforms.Windows )]
    public void TheExtensionStatusOfAnEarlierVersionIsRead()
    {
        var serviceProvider = this.CreateServiceProvider( addUserInterface: true );
        var products = GetProducts( serviceProvider );
        var service = serviceProvider.GetRequiredBackstageService<IIdeExtensionStatusService>();

        Assert.False( service.IsVisualStudioExtensionInstalled );

        products.Members[1]
            .ServiceProvider.GetRequiredBackstageService<IConfigurationManager>()
            .Update<IdeExtensionsStatusConfiguration>( c => c with { IsVisualStudioExtensionInstalled = true } );

        Assert.True( service.IsVisualStudioExtensionInstalled );

        using ( var key = this._registry.GetOrCreateKey( RegistryHiveKind.CurrentUser, IdeExtensionStatusService.KeyPath ) )
        {
            key.SetDWordValue( IdeExtensionStatusService.VisualStudioValueName, 0 );
        }

        Assert.False( service.IsVisualStudioExtensionInstalled );
    }

    /// <summary>
    /// Tests that the inner service providers are created only when needed and disposed with the outer one. An inner
    /// provider that outlived the extension would keep watching the registry of PostSharp.
    /// </summary>
    [PlatformFact( TestPlatforms.Windows )]
    public void InnerServiceProvidersAreDisposedWithTheOuterOne()
    {
        var serviceProvider = this.CreateServiceProvider( isLongRunningProcess: true ).InitializeBackstageServices();
        var products = GetProducts( serviceProvider );

        Assert.False( products.Members[1].IsServiceProviderCreated );

        // Creating the configuration manager of PostSharp starts watching its registry keys.
        _ = products.Members[1].ServiceProvider.GetRequiredBackstageService<IConfigurationManager>();
        Assert.True( this._registry.WatcherCount > 0 );

        ((IDisposable) serviceProvider).Dispose();

        Assert.Equal( 0, this._registry.WatcherCount );
    }

    /// <summary>
    /// Tests that a composite product holds products of different families only, holds no composite product, and keeps
    /// the store of its primary member. Two products of one family would share one store, and every change would be
    /// written to it twice.
    /// </summary>
    [Fact]
    public void ACompositeProductIsValidated()
    {
        Assert.Throws<ArgumentException>( () => BackstageProduct.CreateComposite( MetalamaProduct.Instance, MetalamaProduct.Instance, MetalamaProduct.Instance ) );
        Assert.Throws<ArgumentException>( () => BackstageProduct.CreateComposite( VsxProduct.Instance, MetalamaProduct.Instance ) );
        Assert.Throws<ArgumentException>( () => BackstageProduct.CreateComposite( MetalamaProduct.Instance, VsxProduct.Instance ) );

        // The host must keep the store of the primary member, whose services the outer provider creates.
        Assert.Throws<ArgumentException>( () => BackstageProduct.CreateComposite( PostSharpProduct.Instance, MetalamaProduct.Instance ) );
    }
}
