namespace BCHealthMonitor.Configuration;

public static class OptionsRegistration
{
    private const string BusinessDaysKey = "BCInstance:SchedulerControl:BusinessHours:Days";

    /// <summary>Binds <see cref="HealthMonitorOptions"/> to the whole configuration (Program.cs and tests).</summary>
    public static IServiceCollection AddHealthMonitorOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<HealthMonitorOptions>(configuration);

        // The binder adds configured list items to a list that already has values, so the default Mon-Sat plus a
        // configured Mon-Fri became Mon..Sat,Mon..Fri (Saturday a business day). Configured days replace the default.
        services.PostConfigure<HealthMonitorOptions>(options =>
        {
            var days = configuration.GetSection(BusinessDaysKey).Get<List<string>>();
            if (days is { Count: > 0 })
            {
                options.BCInstance.SchedulerControl.BusinessHours.Days = days;
            }
        });

        return services;
    }
}
