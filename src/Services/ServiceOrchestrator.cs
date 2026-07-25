using System.ServiceProcess;

namespace VeeamDiagCollector.Services;

public enum ServiceAction
{
    Start,
    Stop,
    Restart
}

public sealed record ServicePlan(
    ServiceAction Action,
    IReadOnlyList<string> OrderedServices,
    IReadOnlyList<string> AdditionalDependents,
    IReadOnlyList<string> DisabledServices);

public sealed record ServiceActionResult(string Name, bool Succeeded, string Message, bool Forced = false);

/// <summary>Per-run knobs for service actions.</summary>
public sealed class ServiceActionOptions
{
    /// <summary>How long to wait for one service to reach its target state.</summary>
    public TimeSpan PerServiceTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Kill the hosting process when a service will not stop in time. Off by
    /// default: this is an ungraceful termination, the service gets no chance to
    /// flush state, and for VeeamBackupSvc that can leave the configuration
    /// database mid-transaction.
    /// </summary>
    public bool ForceKillOnStopTimeout { get; set; }

    /// <summary>How long to wait for the SCM to register the kill.</summary>
    public TimeSpan PostKillWait { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Dependency-aware start/stop/restart. The original script called
/// Stop-Service -Force per service in grid order, which meant Windows tore down
/// dependents in whatever order it felt like and restarts frequently left the
/// Backup Service running against a stopped Broker. This plans the order first.
/// </summary>
public static class ServiceOrchestrator
{
    // -----------------------------------------------------------------------
    // Planning
    // -----------------------------------------------------------------------
    public static ServicePlan BuildPlan(ServiceAction action, IReadOnlyList<VeeamServiceInfo> selected)
    {
        var selectedNames = selected.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var disabled = selected
            .Where(s => s.StartMode == ServiceStartMode.Disabled && action != ServiceAction.Stop)
            .Select(s => s.Name)
            .ToList();

        if (action == ServiceAction.Start)
        {
            // Windows starts required dependencies for us; we only need the
            // selected set in an order that doesn't fight that.
            var order = Canonicalize(TopologicalSort(selectedNames, GetDependencies));
            return new ServicePlan(action, order, Array.Empty<string>(), disabled);
        }

        // Stop and Restart both begin with a stop, and stopping a service requires
        // its running dependents to go down first — including ones not selected.
        var closure = new HashSet<string>(selectedNames, StringComparer.OrdinalIgnoreCase);
        foreach (var name in selectedNames)
            foreach (var dependent in GetRunningDependentsRecursive(name))
                closure.Add(dependent);

        var additional = Canonicalize(closure
            .Except(selectedNames, StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

        // Dependencies-first order, then reversed => dependents stop first.
        // AsEnumerable so this binds to Enumerable.Reverse, not List<T>.Reverse (void).
        var stopOrder = Canonicalize(
            TopologicalSort(closure, GetDependencies).AsEnumerable().Reverse());

        return new ServicePlan(action, stopOrder, additional, disabled);
    }

    /// <summary>
    /// Orders nodes so that every dependency appears before the thing that needs
    /// it. Cycles (Windows permits them via delayed load) are broken rather than
    /// throwing — an imperfect order beats refusing to act.
    /// </summary>
    private static List<string> TopologicalSort(
        IEnumerable<string> nodes, Func<string, IEnumerable<string>> getDependencies)
    {
        var all = nodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 1 = visiting, 2 = done

        foreach (var node in all.OrderBy(CoreRank).ThenBy(n => n, StringComparer.OrdinalIgnoreCase))
            Visit(node);

        return ordered;

        void Visit(string node)
        {
            if (state.TryGetValue(node, out var s))
            {
                if (s == 1) return;   // cycle — stop descending
                return;
            }

            state[node] = 1;
            foreach (var dependency in getDependencies(node))
                if (all.Contains(dependency))
                    Visit(dependency);

            state[node] = 2;
            ordered.Add(node);
        }
    }

    /// <summary>
    /// Tie-breaker for services with no declared dependency on each other.
    /// The Backup Service is the product's anchor: start it first, stop it last.
    /// </summary>
    private static int CoreRank(string serviceName) => serviceName.ToLowerInvariant() switch
    {
        "veeambackupsvc" => 0,
        "veeambrokersvc" => 1,
        "veeamcatalogsvc" => 2,
        "veeamdistributionsvc" => 3,
        "veeamtransportsvc" => 4,
        "veeammountsvc" => 5,
        _ => 10
    };

    /// <summary>
    /// ServicesDependedOn reports names in whatever casing the SCM stored
    /// ("rpcss" vs "RpcSs"), which looks sloppy in the confirmation dialog.
    /// Map everything back to the registered spelling.
    /// </summary>
    private static List<string> Canonicalize(IEnumerable<string> names)
    {
        Dictionary<string, string> canonical;
        try
        {
            canonical = ServiceController.GetServices()
                .GroupBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().ServiceName, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return names.ToList();
        }

        return names
            .Select(n => canonical.TryGetValue(n, out var proper) ? proper : n)
            .ToList();
    }

    private static IEnumerable<string> GetDependencies(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            return controller.ServicesDependedOn.Select(s => s.ServiceName).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> GetRunningDependentsRecursive(string serviceName)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(serviceName);
        return found;

        void Walk(string name)
        {
            ServiceController[] dependents;
            try
            {
                using var controller = new ServiceController(name);
                dependents = controller.DependentServices;
            }
            catch
            {
                return;
            }

            foreach (var dependent in dependents)
            {
                using (dependent)
                {
                    try
                    {
                        if (dependent.Status == ServiceControllerStatus.Stopped) continue;
                    }
                    catch
                    {
                        continue;
                    }

                    if (found.Add(dependent.ServiceName))
                        Walk(dependent.ServiceName);
                }
            }
        }
    }

    // -----------------------------------------------------------------------
    // Execution
    // -----------------------------------------------------------------------
    public static List<ServiceActionResult> Execute(
        ServicePlan plan,
        ServiceActionOptions options,
        IProgress<string> log,
        CancellationToken token)
    {
        var results = new List<ServiceActionResult>();

        switch (plan.Action)
        {
            case ServiceAction.Start:
                foreach (var name in plan.OrderedServices)
                    results.Add(StartOne(name, options, log, token));
                break;

            case ServiceAction.Stop:
                foreach (var name in plan.OrderedServices)
                    results.Add(StopOne(name, options, log, token));
                break;

            case ServiceAction.Restart:
                // Full stop of the whole set before any start, so a service never
                // comes up against a dependency that is still going down.
                foreach (var name in plan.OrderedServices)
                    results.Add(StopOne(name, options, log, token));

                log.Report("All targeted services stopped; starting back up…");

                foreach (var name in plan.OrderedServices.Reverse())
                    results.Add(StartOne(name, options, log, token));
                break;
        }

        return results;
    }

    private static ServiceActionResult StartOne(
        string name, ServiceActionOptions options, IProgress<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var controller = new ServiceController(name);
            controller.Refresh();

            if (controller.Status == ServiceControllerStatus.Running)
            {
                log.Report($"  {name}: already running");
                return new ServiceActionResult(name, true, "already running");
            }

            log.Report($"  {name}: starting…");
            controller.Start();
            controller.WaitForStatus(ServiceControllerStatus.Running, options.PerServiceTimeout);
            log.Report($"  {name}: running");
            return new ServiceActionResult(name, true, "started");
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            var message = $"did not reach Running within {options.PerServiceTimeout.TotalSeconds:0}s";
            log.Report($"  !! {name}: {message}");
            return new ServiceActionResult(name, false, message);
        }
        catch (Exception ex)
        {
            var message = Explain(ex);
            log.Report($"  !! {name}: {message}");
            return new ServiceActionResult(name, false, message);
        }
    }

    private static ServiceActionResult StopOne(
        string name, ServiceActionOptions options, IProgress<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var controller = new ServiceController(name);
            controller.Refresh();

            if (controller.Status == ServiceControllerStatus.Stopped)
            {
                log.Report($"  {name}: already stopped");
                return new ServiceActionResult(name, true, "already stopped");
            }

            if (!controller.CanStop)
            {
                // Not stoppable via the SCM — but a hung service that never
                // accepted the stop control lands here too, so force-kill still applies.
                log.Report($"  !! {name}: service reports it cannot be stopped");
                return options.ForceKillOnStopTimeout
                    ? ForceKill(name, options, log, "the service does not accept stop requests")
                    : new ServiceActionResult(name, false, "service reports it cannot be stopped");
            }

            log.Report($"  {name}: stopping…");
            controller.Stop();
            controller.WaitForStatus(ServiceControllerStatus.Stopped, options.PerServiceTimeout);
            log.Report($"  {name}: stopped");
            return new ServiceActionResult(name, true, "stopped");
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            var reason = $"did not reach Stopped within {options.PerServiceTimeout.TotalSeconds:0}s";

            if (!options.ForceKillOnStopTimeout)
            {
                log.Report($"  !! {name}: {reason}");
                return new ServiceActionResult(name, false, reason);
            }

            log.Report($"  !! {name}: {reason} — attempting force kill");
            return ForceKill(name, options, log, reason);
        }
        catch (Exception ex)
        {
            var message = Explain(ex);
            log.Report($"  !! {name}: {message}");
            return new ServiceActionResult(name, false, message);
        }
    }

    /// <summary>
    /// Last resort for a service that will not stop: terminate its host process.
    /// Refuses when the process hosts other services (a shared svchost), because
    /// killing it would take down services the operator never selected.
    /// </summary>
    private static ServiceActionResult ForceKill(
        string name, ServiceActionOptions options, IProgress<string> log, string reason)
    {
        int pid;
        try
        {
            pid = NativeServiceApi.GetServiceProcessId(name);
        }
        catch (Exception ex)
        {
            var message = $"{reason}; could not resolve the process ID ({ex.Message})";
            log.Report($"  !! {name}: {message}");
            return new ServiceActionResult(name, false, message);
        }

        if (pid <= 0)
        {
            var message = $"{reason}; no host process ID reported (the service may be mid-shutdown)";
            log.Report($"  !! {name}: {message}");
            return new ServiceActionResult(name, false, message);
        }

        // PID 0 is the idle process and 4 is System — never touchable, and a
        // request to kill either means we resolved the wrong thing.
        if (pid is 0 or 4)
        {
            var message = $"{reason}; refusing to kill PID {pid} (a protected system process)";
            log.Report($"  !! {name}: {message}");
            return new ServiceActionResult(name, false, message);
        }

        var shared = NativeServiceApi.GetServicesSharingProcess(pid, name);
        if (shared.Count > 0)
        {
            var message = $"{reason}; refusing to kill PID {pid} because it also hosts " +
                          $"{shared.Count} other service(s): {string.Join(", ", shared.Take(8))}" +
                          (shared.Count > 8 ? ", …" : "");
            log.Report($"  !! {name}: {message}");
            return new ServiceActionResult(name, false, message);
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            var image = SafeProcessName(process);

            log.Report($"  {name}: killing PID {pid} ({image})…");
            process.Kill(entireProcessTree: true);
            process.WaitForExit((int)options.PostKillWait.TotalMilliseconds);

            // The process being gone is not the same as the SCM agreeing the
            // service is Stopped; wait for the service state to catch up.
            using var controller = new ServiceController(name);
            try
            {
                controller.WaitForStatus(ServiceControllerStatus.Stopped, options.PostKillWait);
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                var message = $"killed PID {pid}, but the service still does not report Stopped";
                log.Report($"  !! {name}: {message}");
                return new ServiceActionResult(name, false, message, Forced: true);
            }

            log.Report($"  {name}: stopped by killing PID {pid}");
            return new ServiceActionResult(name, true, $"force-killed PID {pid} ({image})", Forced: true);
        }
        catch (ArgumentException)
        {
            // Process exited between the lookup and the kill — that is a success.
            log.Report($"  {name}: host process already gone");
            return new ServiceActionResult(name, true, "host process exited on its own", Forced: true);
        }
        catch (Exception ex)
        {
            var message = $"{reason}; force kill of PID {pid} failed: {Explain(ex)}";
            log.Report($"  !! {name}: {message}");
            return new ServiceActionResult(name, false, message, Forced: true);
        }
    }

    private static string SafeProcessName(System.Diagnostics.Process process)
    {
        try { return process.ProcessName + ".exe"; }
        catch { return "unknown"; }
    }

    /// <summary>Turn Win32 service errors into something an operator can act on.</summary>
    private static string Explain(Exception ex)
    {
        var inner = ex.InnerException ?? ex;
        return inner switch
        {
            System.ComponentModel.Win32Exception { NativeErrorCode: 5 } =>
                "access denied — run the tool as Administrator",
            System.ComponentModel.Win32Exception { NativeErrorCode: 1058 } =>
                "the service is disabled (change Start Type before starting it)",
            System.ComponentModel.Win32Exception { NativeErrorCode: 1053 } =>
                "the service did not respond to the start request in time",
            System.ComponentModel.Win32Exception { NativeErrorCode: 1051 } =>
                "other running services depend on this one",
            System.ComponentModel.Win32Exception { NativeErrorCode: 1056 } =>
                "an instance of the service is already running",
            _ => $"{inner.GetType().Name}: {inner.Message}"
        };
    }
}
