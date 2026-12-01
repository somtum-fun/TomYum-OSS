namespace TomYum.Server.Cluster;

/// <summary>
/// Runs <see cref="Inner"/> only while this node leads the cluster (<see cref="ClusterLeadership"/>): it starts when
/// the node becomes leader and stops when it stops leading, so jobs that write shared tables run once in the
/// cluster. With the cluster off it simply runs, as before.
/// </summary>
public sealed class LeaderOnlyHostedService : BackgroundService
{
    private readonly ClusterLeadership _leadership;
    private readonly ILogger<LeaderOnlyHostedService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _running;

    /// <summary>Wraps <paramref name="inner"/>.</summary>
    public LeaderOnlyHostedService(IHostedService inner, ClusterLeadership leadership, ILogger<LeaderOnlyHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Inner = inner;
        _leadership = leadership;
        _logger = logger;
    }

    /// <summary>The job it runs.</summary>
    public IHostedService Inner { get; }

    /// <summary>Whether the job is running on this node now.</summary>
    public bool Running => _running;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _leadership.WaitUntilLeaderAsync(stoppingToken).ConfigureAwait(false);
                if (_leadership.Clustered)
                    _logger.LogInformation("Cluster: {Job} runs here (this node leads).", Inner.GetType().Name);
                await SetRunningAsync(true, stoppingToken).ConfigureAwait(false);
                await _leadership.WaitUntilNotLeaderAsync(stoppingToken).ConfigureAwait(false);
                _logger.LogInformation("Cluster: {Job} stops here (this node no longer leads).", Inner.GetType().Name);
                await SetRunningAsync(false, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await SetRunningAsync(false, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    private async Task SetRunningAsync(bool run, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (run == _running)
                return;
            if (run)
                await Inner.StartAsync(cancellationToken).ConfigureAwait(false);
            else
                await Inner.StopAsync(cancellationToken).ConfigureAwait(false);
            _running = run;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>Registering jobs that run on the cluster's leader only.</summary>
public static class LeaderOnlyServiceCollectionExtensions
{
    /// <summary>Adds <typeparamref name="T"/> as a job that runs on the leader only (<see cref="LeaderOnlyHostedService"/>).</summary>
    public static IServiceCollection AddLeaderHostedService<T>(this IServiceCollection services)
        where T : class, IHostedService =>
        services.AddLeaderHostedService(sp => ActivatorUtilities.CreateInstance<T>(sp));

    /// <summary>Adds the job <paramref name="factory"/> makes as one that runs on the leader only.</summary>
    public static IServiceCollection AddLeaderHostedService<T>(this IServiceCollection services, Func<IServiceProvider, T> factory)
        where T : class, IHostedService
    {
        ArgumentNullException.ThrowIfNull(factory);
        // Not AddHostedService(factory): that keeps one registration per type (TryAddEnumerable), and every
        // leader job is a LeaderOnlyHostedService, so all but the first would be dropped without a word.
        return services.AddSingleton<IHostedService>(sp => new LeaderOnlyHostedService(
            factory(sp), sp.GetRequiredService<ClusterLeadership>(), sp.GetRequiredService<ILogger<LeaderOnlyHostedService>>()));
    }
}
