using System;
using Polly;
using Polly.Retry;

namespace Crimson.Utils;

/// <summary>
/// The schedule every store uses to reach its service: five more tries over about a minute. Only for requests
/// that can be repeated safely; sign-in and activation requests spend one-time codes.
/// </summary>
public static class ConnectionRetry
{
    internal const int Retries = 5;
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(2);

    public static void Configure<T>(RetryStrategyOptions<T> options)
    {
        options.MaxRetryAttempts = Retries;
        options.BackoffType = DelayBackoffType.Exponential;
        options.Delay = FirstDelay;
        options.UseJitter = true;
    }

    internal static ResiliencePipeline Create(Func<Exception, bool> isConnectionFailure, TimeSpan? delay = null)
    {
        var options = new RetryStrategyOptions { ShouldHandle = new PredicateBuilder().Handle(isConnectionFailure) };
        Configure(options);
        options.Delay = delay ?? FirstDelay;
        return new ResiliencePipelineBuilder().AddRetry(options).Build();
    }
}
