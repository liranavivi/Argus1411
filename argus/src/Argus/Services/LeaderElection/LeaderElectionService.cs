using Argus.Configuration;
using Argus.Services.Metrics;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Options;

namespace Argus.Services.LeaderElection;

/// <summary>
/// Kubernetes Lease-based leader election service.
/// All pods execute the same business logic; only the leader sends NOC HTTP calls.
/// </summary>
public class LeaderElectionService : BackgroundService, ILeaderElectionService
{
    private readonly ILogger<LeaderElectionService> _logger;
    private readonly LeaderElectionConfiguration _config;
    private readonly IArgusMetrics _metrics;
    private readonly string _namespace;
    private readonly IKubernetes _client;

    private volatile bool _isLeader;
    private volatile string? _currentLeaderIdentity;
    private readonly object _leadershipLock = new();

    public bool IsLeader => _isLeader;
    public string PodIdentity { get; }
    public string? CurrentLeaderIdentity => _currentLeaderIdentity;

    public event EventHandler<bool>? OnLeadershipChanged;

    public LeaderElectionService(
        ILogger<LeaderElectionService> logger,
        IOptions<ArgusConfiguration> options,
        IArgusMetrics metrics)
    {
        _logger = logger;
        _config = options.Value.LeaderElection;
        _metrics = metrics;
        _namespace = options.Value.K8sLayer.Kubernetes.Namespace;
        
        // Get pod identity from environment variable (set via downward API)
        PodIdentity = Environment.GetEnvironmentVariable("POD_NAME") 
            ?? $"argus-{Guid.NewGuid():N}";

        // Initialize K8s client
        var k8sConfig = options.Value.K8sLayer.Kubernetes.UseInClusterConfig
            ? KubernetesClientConfiguration.InClusterConfig()
            : KubernetesClientConfiguration.BuildConfigFromConfigFile();
        _client = new Kubernetes(k8sConfig);

        _logger.LogInformation(
            "LeaderElectionService initialized. PodIdentity={PodIdentity}, LeaseName={LeaseName}, " +
            "Namespace={Namespace}, LeaseDuration={LeaseDuration}s, RenewInterval={RenewInterval}s",
            PodIdentity, _config.LeaseName, _namespace, 
            _config.LeaseDurationSeconds, _config.RenewIntervalSeconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Leader election starting. PodIdentity={PodIdentity}",
            PodIdentity);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_isLeader)
                {
                    await RenewLeaseAsync(stoppingToken);
                }
                else
                {
                    await TryAcquireLeaseAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, 
                    "Leader election cycle failed. PodIdentity={PodIdentity}, IsLeader={IsLeader}",
                    PodIdentity, _isLeader);
            }

            var interval = _isLeader 
                ? TimeSpan.FromSeconds(_config.RenewIntervalSeconds)
                : TimeSpan.FromSeconds(_config.RetryIntervalSeconds);
            
            await Task.Delay(interval, stoppingToken);
        }

        // On shutdown, try to release leadership gracefully
        if (_isLeader)
        {
            _logger.LogInformation(
                "Pod shutting down, releasing leadership. PodIdentity={PodIdentity}",
                PodIdentity);
            SetLeadershipStatus(false, null);
        }
    }

    private async Task TryAcquireLeaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            var lease = await GetOrCreateLeaseAsync(cancellationToken);
            if (lease == null) return;

            var holder = lease.Spec?.HolderIdentity;
            var renewTime = lease.Spec?.RenewTime;
            var leaseDuration = lease.Spec?.LeaseDurationSeconds ?? _config.LeaseDurationSeconds;

            // Check if lease is expired or held by us
            var isExpired = renewTime == null || 
                (DateTime.UtcNow - renewTime.Value.ToUniversalTime()).TotalSeconds > leaseDuration;
            var isHeldByUs = holder == PodIdentity;

            if (isExpired || isHeldByUs)
            {
                // Try to acquire the lease
                lease.Spec ??= new V1LeaseSpec();
                lease.Spec.HolderIdentity = PodIdentity;
                lease.Spec.LeaseDurationSeconds = _config.LeaseDurationSeconds;
                lease.Spec.AcquireTime = isHeldByUs ? lease.Spec.AcquireTime : DateTime.UtcNow;
                lease.Spec.RenewTime = DateTime.UtcNow;

                await _client.CoordinationV1.ReplaceNamespacedLeaseAsync(
                    lease, _config.LeaseName, _namespace, cancellationToken: cancellationToken);

                SetLeadershipStatus(true, PodIdentity);
            }
            else
            {
                // Lease is held by another pod
                _currentLeaderIdentity = holder;
                
                if (_isLeader)
                {
                    // We lost leadership
                    SetLeadershipStatus(false, holder);
                }
                else
                {
                    _logger.LogDebug(
                        "FOLLOWER: Lease held by {Leader}. PodIdentity={PodIdentity}",
                        holder, PodIdentity);
                }
            }
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            _logger.LogDebug(
                "FOLLOWER: Lost race for lease. PodIdentity={PodIdentity}",
                PodIdentity);
        }
    }

    private async Task RenewLeaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            var lease = await _client.CoordinationV1.ReadNamespacedLeaseAsync(
                _config.LeaseName, _namespace, cancellationToken: cancellationToken);

            // Verify we still hold the lease
            if (lease.Spec?.HolderIdentity != PodIdentity)
            {
                _logger.LogWarning(
                    "LEADER: Lost leadership to {NewLeader}. PodIdentity={PodIdentity}",
                    lease.Spec?.HolderIdentity, PodIdentity);
                SetLeadershipStatus(false, lease.Spec?.HolderIdentity);
                return;
            }

            // Renew the lease
            lease.Spec.RenewTime = DateTime.UtcNow;

            await _client.CoordinationV1.ReplaceNamespacedLeaseAsync(
                lease, _config.LeaseName, _namespace, cancellationToken: cancellationToken);

            _logger.LogDebug(
                "LEADER: Lease renewed. PodIdentity={PodIdentity}",
                PodIdentity);
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            _logger.LogWarning(
                "LEADER: Failed to renew lease (conflict). PodIdentity={PodIdentity}",
                PodIdentity);
            SetLeadershipStatus(false, null);
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            _logger.LogWarning(
                "LEADER: Lease not found. PodIdentity={PodIdentity}",
                PodIdentity);
            SetLeadershipStatus(false, null);
        }
    }

    private async Task<V1Lease?> GetOrCreateLeaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _client.CoordinationV1.ReadNamespacedLeaseAsync(
                _config.LeaseName, _namespace, cancellationToken: cancellationToken);
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Lease doesn't exist, try to create it
            try
            {
                var newLease = new V1Lease
                {
                    Metadata = new V1ObjectMeta
                    {
                        Name = _config.LeaseName,
                        NamespaceProperty = _namespace
                    },
                    Spec = new V1LeaseSpec
                    {
                        HolderIdentity = PodIdentity,
                        LeaseDurationSeconds = _config.LeaseDurationSeconds,
                        AcquireTime = DateTime.UtcNow,
                        RenewTime = DateTime.UtcNow
                    }
                };

                var created = await _client.CoordinationV1.CreateNamespacedLeaseAsync(
                    newLease, _namespace, cancellationToken: cancellationToken);

                _logger.LogInformation(
                    "LEADER: Created lease and acquired leadership. PodIdentity={PodIdentity}",
                    PodIdentity);

                SetLeadershipStatus(true, PodIdentity);
                return created;
            }
            catch (k8s.Autorest.HttpOperationException createEx) when (createEx.Response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                // Another pod created it first, read it again
                _logger.LogDebug(
                    "FOLLOWER: Lost race to create lease. PodIdentity={PodIdentity}",
                    PodIdentity);

                return await _client.CoordinationV1.ReadNamespacedLeaseAsync(
                    _config.LeaseName, _namespace, cancellationToken: cancellationToken);
            }
        }
    }

    private void SetLeadershipStatus(bool isLeader, string? leaderIdentity)
    {
        lock (_leadershipLock)
        {
            var wasLeader = _isLeader;
            _isLeader = isLeader;
            _currentLeaderIdentity = leaderIdentity;

            // Update metrics
            _metrics.SetLeaderElectionState(isLeader);

            if (wasLeader != isLeader)
            {
                if (isLeader)
                {
                    _logger.LogInformation(
                        "*** Pod elected as LEADER ***. PodIdentity={PodIdentity}",
                        PodIdentity);
                }
                else
                {
                    _logger.LogInformation(
                        "*** Pod elected as FOLLOWER ***. PodIdentity={PodIdentity}, CurrentLeader={CurrentLeader}",
                        PodIdentity, leaderIdentity ?? "unknown");
                }

                OnLeadershipChanged?.Invoke(this, isLeader);
            }
        }
    }
}
