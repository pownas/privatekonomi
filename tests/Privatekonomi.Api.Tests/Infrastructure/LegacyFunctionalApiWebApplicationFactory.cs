using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Privatekonomi.Api.Controllers;
using Privatekonomi.Core.Data;
using Privatekonomi.Core.Services;

namespace Privatekonomi.Api.Tests.Infrastructure;

// Only legacy controller behavior tests opt out; security tests use the unmodified host.
public sealed class LegacyFunctionalApiWebApplicationFactory(string databaseName)
    : ApiWebApplicationFactory(databaseName)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<AuthorizationOptions>(options => options.FallbackPolicy = null);
            services.Configure<MvcOptions>(options => options.Conventions.Add(new EnableLegacyControllers()));
            services.AddScoped<ITransactionService>(provider => new TransactionService(
                provider.GetRequiredService<IDbContextFactory<PrivatekonomyContext>>(),
                provider.GetRequiredService<ICategoryRuleService>(),
                provider.GetRequiredService<IAuditLogService>()));
        });
    }

    private sealed class EnableLegacyControllers : IApplicationModelConvention
    {
        public void Apply(ApplicationModel application)
        {
            foreach (var controller in application.Controllers)
            {
                foreach (var filter in controller.Filters.OfType<LegacyApiDisabledAttribute>().ToArray())
                    controller.Filters.Remove(filter);
            }
        }
    }
}
