using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Bayubai.Identity.Accounts;
using Bayubai.Identity.Domain;
using Bayubai.Identity.Email;
using Bayubai.Identity.Endpoints;
using Bayubai.Identity.External;
using Bayubai.Identity.Persistence;
using Bayubai.Identity.Security;
using Bayubai.SharedKernel.Consultants;
using Bayubai.SharedKernel.Persistence;
using Bayubai.SharedKernel.Web;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Bayubai.Identity;

public static class IdentityModule
{
    public const string ConnectionStringName = "bayubai";

    public static IReadOnlyList<string> ErrorCodes => IdentityErrors.Codes;

    public static IHostApplicationBuilder AddIdentityModule(this IHostApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddOptions<IdentityModuleOptions>().Bind(builder.Configuration.GetSection(IdentityModuleOptions.Section));
        services.AddOptions<FrontendOptions>()
            .Bind(builder.Configuration.GetSection(FrontendOptions.Section))
            .Validate(frontend => frontend.IsValid(), "Frontend:Origins and Frontend:ClientAppUrl must be absolute http(s) URLs.")
            .ValidateOnStart();
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentConsultant, HttpCurrentConsultant>();
        builder.AddIdentityPersistence();

        // Keys live in the database so sessions and OAuth state survive restarts and are shared by every replica; an explicit store also wins over the Container Apps one.
        var dataProtection = services.AddDataProtection()
            .SetApplicationName("Bayubai")
            .PersistKeysToDbContext<IdentityModuleDbContext>();
        ProtectKeys(dataProtection, builder.Configuration, builder.Environment);

        services.AddIdentityCore<User>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<IdentityModuleDbContext>()
            .AddSignInManager();
        // Zero means every request re-checks the user and security stamp, so a deleted or role-changed account cannot keep acting on a cached cookie.
        services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.Zero);

        var authentication = services.AddAuthentication(IdentityConstants.ApplicationScheme);
        authentication.AddIdentityCookies();
        ExternalProviders.Register(authentication, builder.Configuration, builder.Environment);
        services.ConfigureApplicationCookie(ConfigureSessionCookie);
        services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
            .Configure<IOptions<IdentityModuleOptions>>((cookie, identity) => cookie.Cookie.Domain = identity.Value.CookieDomain);

        services.AddAuthorizationBuilder()
            .AddPolicy(IdentityPolicies.Consultant, policy => policy.RequireRole(IdentityRoles.Consultant))
            .AddPolicy(IdentityPolicies.Admin, policy => policy.RequireRole(IdentityRoles.Admin));

        services.AddSingleton<ReturnUrlPolicy>();
        services.AddScoped<AccountService>();
        services.AddScoped<AccountDeletionService>();

        services.AddOptions<EmailOptions>()
            .Bind(builder.Configuration.GetSection(EmailOptions.Section))
            .PostConfigure<IConfiguration>((email, configuration) =>
                email.ApplyConnectionString(configuration.GetConnectionString(EmailOptions.ConnectionStringName)));
        services.AddSingleton<IEmailSender, SmtpEmailSender>();

        services.AddRateLimiter(options => options.AddPolicy(EmailSignInEndpoints.StartRateLimit, http =>
            RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = http.RequestServices.GetRequiredService<IOptions<IdentityModuleOptions>>().Value.EmailStartsPerAddressWindow,
                    Window = EmailSignInEndpoints.ThrottleWindow.ToTimeSpan(),
                })));
        return builder;
    }

    public static IEndpointRouteBuilder MapIdentityEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/identity").WithTags("Identity");
        group.MapEmailSignIn();
        group.MapProfile();
        group.MapExternalSignIn();
        group.MapAdmin();
        group.MapInvitations();
        return app;
    }

    public static IHostApplicationBuilder AddIdentityPersistence(this IHostApplicationBuilder builder)
    {
        builder.Services.TryAddScoped<ICurrentConsultant, NoCurrentConsultant>();
        builder.Services.AddDbContext<IdentityModuleDbContext>((services, options) =>
            options.UseNpgsql(
                services.GetRequiredService<IConfiguration>().GetConnectionString(ConnectionStringName),
                IdentityModuleDbContext.ConfigureNpgsql));
        // Retries are off so explicit transactions work without an execution strategy wrapper.
        builder.EnrichNpgsqlDbContext<IdentityModuleDbContext>(settings => settings.DisableRetry = true);
        return builder;
    }

    public static async Task MigrateIdentityDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        await db.Database.MigrateAsync(cancellationToken);
    }

    public static async Task GrantIdentityDatabaseAccessAsync(this IServiceProvider services, string role, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken);
        await PostgresAccess.GrantDataAccessAsync(db.Database.GetDbConnection(), IdentityModuleDbContext.Schema, role, cancellationToken);
    }

    // Whoever reads a plain key from the database or a backup can sign a session cookie for any user.
    private static void ProtectKeys(IDataProtectionBuilder dataProtection, IConfiguration configuration, IHostEnvironment environment)
    {
        const string Setting = $"{IdentityModuleOptions.Section}:{nameof(IdentityModuleOptions.DataProtectionCertificate)}";
        if (configuration[Setting] is { Length: > 0 } certificate)
        {
            dataProtection.ProtectKeysWithCertificate(X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(certificate), password: null));
        }
        else if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException($"{Setting} is required outside Development.");
        }
    }

    private static void ConfigureSessionCookie(CookieAuthenticationOptions options)
    {
        options.Cookie.Name = "bb_session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        // An API answers with status codes; redirects to a login page make no sense to a SPA.
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    }
}
