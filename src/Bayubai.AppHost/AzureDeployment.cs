using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.AppContainers;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.KeyVault;

namespace Bayubai.AppHost;

// Production on Azure; the web apps are static files that the deploy workflow uploads to Static Web Apps, so they are not in this model.
internal static class AzureDeployment
{
    public static void AddAzureDeployment(this IDistributedApplicationBuilder builder)
    {
        // Read from configuration (Deploy__* variables in the deploy workflow) so names stay free of characters that environment variables dislike.
        var domain = builder.AddParameterFromConfiguration("domain", "Deploy:Domain");
        var vaultName = builder.AddParameterFromConfiguration("key-vault", "Deploy:KeyVault");
        // Fixed, because a generated default would change on every publish and Azure cannot rename the server admin.
        var postgresUser = builder.AddParameter("postgres-user", "bayubai", publishValueAsDefault: true);
        var postgresPassword = builder.AddParameterFromConfiguration("postgres-password", "Deploy:PostgresPassword", secret: true);
        var appRolePassword = builder.AddParameterFromConfiguration("postgres-app-password", "Deploy:PostgresAppPassword", secret: true);

        // The hosted Aspire dashboard would be another public surface and cost; Application Insights covers production.
        builder.AddAzureContainerAppEnvironment("bb").WithDashboard(false);
        var vault = builder.AddAzureKeyVault("secrets").PublishAsExisting(vaultName, null)
            // The default grant covers the whole vault, which also holds the server admin's password; GrantReferencedSecrets gives the API its own secrets only.
            .ClearDefaultRoleAssignments();
        var insights = builder.AddAzureApplicationInsights("insights");
        var postgres = builder.AddAzurePostgresFlexibleServer("postgres")
            .WithPasswordAuthentication(vault, postgresUser, postgresPassword);
        postgres.AddDatabase(DatabaseAccess.Database);

        // Written out instead of WithReference so the API gets only its own role and both verify the server certificate against the host name.
        ReferenceExpression ConnectionString(ReferenceExpression user, IResourceBuilder<ParameterResource> password) => ReferenceExpression.Create(
            $"Host={postgres.Resource.HostName};Database={DatabaseAccess.Database};Username={user};Password={password};SSL Mode=VerifyFull");

        builder.AddProject<Projects.Bayubai_MigrationService>("migrations")
            .WithEnvironment($"ConnectionStrings__{DatabaseAccess.Database}", ConnectionString(ReferenceExpression.Create($"{postgresUser}"), postgresPassword))
            .WithAppRoleSetup(appRolePassword)
            .WithReference(insights)
            .PublishAsAzureContainerAppJob();

        var apiIdentity = builder.AddAzureUserAssignedIdentity("api-identity");
        var api = builder.AddProject<Projects.Bayubai_Api>("api")
            .WithAzureUserAssignedIdentity(apiIdentity)
            .WithExternalHttpEndpoints()
            .WithEnvironment($"ConnectionStrings__{DatabaseAccess.Database}", ConnectionString(ReferenceExpression.Create($"{DatabaseAccess.AppRole}"), appRolePassword))
            .WithReference(insights)
            .WithEnvironment("Frontend__Origins__0", ReferenceExpression.Create($"https://app.{domain}"))
            .WithEnvironment("Frontend__Origins__1", ReferenceExpression.Create($"https://studio.{domain}"))
            .WithEnvironment("Frontend__ClientAppUrl", ReferenceExpression.Create($"https://app.{domain}"))
            .WithEnvironment("Identity__AdminEmails__0", vault.GetSecret("admin-email"))
            .WithEnvironment("Identity__DataProtectionCertificate", vault.GetSecret("data-protection-certificate"))
            .WithEnvironment("Email__From", ReferenceExpression.Create($"Баюбай <no-reply@{domain}>"))
            .WithEnvironment("Email__Host", "smtp-relay.brevo.com")
            .WithEnvironment("Email__Port", "587")
            .WithEnvironment("Email__UseStartTls", "true")
            .WithEnvironment("Email__UserName", vault.GetSecret("email-username"))
            .WithEnvironment("Email__Password", vault.GetSecret("email-password"))
            .PublishAsAzureContainerApp((infrastructure, app) =>
            {
                // One warm replica avoids cold starts for parents; the budget alert is sized for it.
                app.Template.Scale.MinReplicas = 1;
                app.Template.Scale.MaxReplicas = 2;
            });

        // Probes are experimental in Aspire 13.5; without one Container Apps only checks that the port accepts TCP.
#pragma warning disable ASPIREPROBES001
        api.WithHttpProbe(ProbeType.Liveness, "/alive");
#pragma warning restore ASPIREPROBES001

        // Off until the api host's DNS records and managed certificate exist (deploy/README.md); on, every deploy keeps the binding.
        if (bool.TryParse(builder.Configuration["Deploy:CustomDomain"], out var customDomain) && customDomain)
        {
            var apiHost = builder.AddParameterFromConfiguration("api-host", "Deploy:ApiHost");
            var apiCertificate = builder.AddParameterFromConfiguration("api-certificate", "Deploy:ApiCertificate");
            api.PublishAsAzureContainerApp((infrastructure, app) => app.ConfigureCustomDomain(apiHost, apiCertificate));
        }

        // A provider is listed in appsettings.json only once its secrets are in the vault, because a missing secret fails the revision.
        foreach (var provider in builder.Configuration.GetSection("Deploy:Providers").GetChildren().Select(item => item.Value!))
        {
            AddProvider(api, vault, provider);
        }

        // Last, so it sees the secrets of every provider above.
        api.PublishAsAzureContainerApp((infrastructure, app) => GrantReferencedSecrets(infrastructure, app, apiIdentity.Resource));

        builder.AddBicepTemplate("web", "Templates/web.bicep");
    }

    // Key Vault grants work per secret, so the API's identity is given exactly the secrets its own template references.
    private static void GrantReferencedSecrets(AzureResourceInfrastructure infrastructure, ContainerApp app, AzureUserAssignedIdentityResource identity)
    {
        var principalId = identity.PrincipalId.AsProvisioningParameter(infrastructure);
        var role = BicepFunction.GetSubscriptionResourceId("Microsoft.Authorization/roleDefinitions", KeyVaultBuiltInRole.KeyVaultSecretsUser.ToString());
        foreach (var secret in infrastructure.GetProvisionableResources().OfType<KeyVaultSecret>().ToList())
        {
            var grant = new RoleAssignment($"{secret.BicepIdentifier}_user")
            {
                Name = BicepFunction.CreateGuid(secret.Id, principalId, role),
                Scope = new IdentifierExpression(secret.BicepIdentifier),
                PrincipalType = RoleManagementPrincipalType.ServicePrincipal,
                PrincipalId = principalId,
                RoleDefinitionId = role,
            };
            infrastructure.Add(grant);
            // A revision that starts before the grant cannot read the secret and fails.
            app.DependsOn.Add(grant);
        }
    }

    private static void AddProvider(IResourceBuilder<ProjectResource> api, IResourceBuilder<AzureKeyVaultResource> vault, string provider)
    {
        if (provider == "Telegram")
        {
            api.WithEnvironment("Identity__TelegramBotToken", vault.GetSecret("telegram-bot-token"))
                .WithEnvironment("Identity__TelegramBotName", vault.GetSecret("telegram-bot-name"));
            return;
        }

        var key = provider.ToLowerInvariant();
        api.WithEnvironment($"Identity__Providers__{provider}__ClientId", vault.GetSecret($"{key}-client-id"))
            .WithEnvironment($"Identity__Providers__{provider}__ClientSecret", vault.GetSecret($"{key}-client-secret"));
    }
}
