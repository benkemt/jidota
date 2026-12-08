using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Jidota.Web.Dashboard;

/// <summary>
/// The Blazor Server dashboard in the host of the instance (ARCHITECTURE.md §2.2 Local API, dashboard; ticket 33): served by
/// the running instance on <c>127.0.0.1</c>, behind the same token check as the API (<see cref="ApiTokenMiddleware"/>): the
/// dashboard URL of <c>jidota status</c> carries the token once and sets the cookie (ticket 31), which the page, its script
/// and its SignalR circuit then send.
/// </summary>
internal static class DashboardSetup
{
    /// <summary>The name of the static web assets manifest of the tool (Blazor's <c>blazor.web.js</c>).</summary>
    private const string AssetsManifest = "jidota.staticwebassets.endpoints.json";

    /// <summary>
    /// Razor components on the server, the data of the Jobs view and the client of the API its actions go through, and the
    /// data of the Spending and Run views.
    /// <see cref="JobsBoardQuery"/> needs the <see cref="Data.JidotaDatabase"/> and <see cref="JidotaPaths"/> of <c>serve</c>.
    /// </summary>
    public static IServiceCollection AddDashboard(this IServiceCollection services)
    {
        services.AddRazorComponents().AddInteractiveServerComponents();
        // The keys that protect Blazor's prerendered state and the antiforgery token, held in memory: by default they are
        // written to the user's profile (%LOCALAPPDATA%\ASP.NET, ~/.aspnet), outside the jidota folder (§3 Boundaries). Nothing
        // they protect outlives the instance: a new start writes a new API token, and every page is opened again with it.
        services.AddDataProtection();
        services.Configure<KeyManagementOptions>(options =>
        {
            options.XmlRepository = new InMemoryKeys();
            // Never written anywhere, so not encrypted at rest; set, so the key manager does not warn that it is not.
            options.XmlEncryptor = new NullXmlEncryptor();
        });
        services.AddSingleton<JobsBoardQuery>();
        services.AddSingleton<IJobsDashboardData, JobsDashboardData>();
        services.AddSingleton<ILocalApiClient, LocalApiClient>();
        // The Spending view (ticket 34).
        services.AddSingleton<ISpendingData, SpendingQuery>();
        // The Run view: replay and comparison (ticket 35).
        services.AddSingleton<IRunData, RunQuery>();
        return services;
    }

    /// <summary>
    /// <c>blazor.web.js</c> from the static web assets of the build: from the bin folder, as <c>dotnet run</c> and the tests run
    /// the tool, the files stay in the NuGet cache and the development manifest points to them; once packed as a tool, they
    /// are in <c>wwwroot</c> next to it. Called whatever the environment, which the empty builder leaves at Production.
    /// </summary>
    public static IWebHostBuilder UseDashboardAssets(this IWebHostBuilder web) => web.UseStaticWebAssets();

    /// <summary>
    /// The token check in front of everything (the dashboard included), then the routes of the API and the pages. Antiforgery
    /// is the one Blazor requires for its endpoints.
    /// </summary>
    public static IApplicationBuilder UseLocalApiAndDashboard(this IApplicationBuilder app)
    {
        app.UseMiddleware<ApiTokenMiddleware>();
        app.UseRouting();
        app.UseAntiforgery();
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapLocalApi();
            endpoints.MapDashboard();
        });
        return app;
    }

    /// <summary>The pages, interactive on the server, and the static assets of the build when its manifest is there.</summary>
    public static IEndpointRouteBuilder MapDashboard(this IEndpointRouteBuilder endpoints)
    {
        var manifest = Path.Combine(AppContext.BaseDirectory, AssetsManifest);
        if (File.Exists(manifest))
            endpoints.MapStaticAssets(manifest);
        endpoints.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        return endpoints;
    }
}

/// <summary>The data protection keys of one instance, in memory only (<see cref="DashboardSetup.AddDashboard"/>).</summary>
internal sealed class InMemoryKeys : IXmlRepository
{
    private readonly List<XElement> _elements = [];

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        lock (_elements)
            return [.. _elements.Select(element => new XElement(element))];
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        lock (_elements)
            _elements.Add(new XElement(element));
    }
}
