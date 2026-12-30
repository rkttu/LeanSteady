using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>A Redis instance running in its own temporary LeanSteady guest.</summary>
public sealed class LeanSteadyRedisResource : ExecutableResource, IResourceWithConnectionString
{
    internal const string EndpointName = "redis";

    internal LeanSteadyRedisResource(string name, string runner, ParameterResource password)
        : base(name, runner, Path.GetDirectoryName(runner)!)
    {
        PrimaryEndpoint = new EndpointReference(this, EndpointName);
        ConnectionStringExpression = ReferenceExpression.Create(
            $"127.0.0.1:{PrimaryEndpoint.Property(EndpointProperty.Port)},password={password}");
    }

    /// <summary>Gets the dynamically allocated TCP endpoint.</summary>
    public EndpointReference PrimaryEndpoint { get; }

    /// <summary>Gets the StackExchange.Redis connection string expression for this session.</summary>
    public ReferenceExpression ConnectionStringExpression { get; }
}
