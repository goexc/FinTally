using FinTally.Application.Services;
using Microsoft.Extensions.DependencyInjection;

namespace FinTally.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddFinTallyApplication(this IServiceCollection services)
    {
        services.AddSingleton<SystemOverviewService>();
        services.AddSingleton<SupplierManagementService>();
        services.AddSingleton<MaterialImportService>();
        services.AddSingleton<MaterialPriceTrendService>();
        services.AddSingleton<PurchaseImportService>();
        services.AddSingleton<PurchaseQueryExportService>();
        services.AddSingleton<AccountingService>();
        services.AddSingleton<ReconciliationService>();
        services.AddSingleton<SystemMaintenanceService>();
        return services;
    }
}
