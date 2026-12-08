namespace BCHealthMonitor.Configuration;

public static class OptionsRegistration
{
    private const string BusinessHoursKey = "BCInstance:SchedulerControl:BusinessHours";

    /// <summary>Binds <see cref="HealthMonitorOptions"/> to the whole configuration (Program.cs and tests).</summary>
    public static IServiceCollection AddHealthMonitorOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<HealthMonitorOptions>(configuration);

        // The binder adds configured list items to a list that already has values, so the default Mon-Sat plus a
        // configured Mon-Fri became Mon..Sat,Mon..Fri (Saturday a business day). Configured days replace the default.
        services.PostConfigure<HealthMonitorOptions>(options =>
        {
            // Look for the key itself: an explicit "Days": [] (no business day) has no children, but is configured.
            var days = configuration.GetSection(BusinessHoursKey).GetChildren()
                .FirstOrDefault(c => c.Key.Equals("Days", StringComparison.OrdinalIgnoreCase));
            if (days != null)
            {
                options.BCInstance.SchedulerControl.BusinessHours.Days = days.Get<List<string>>() ?? [];
            }
        });

        return services;
    }
}
