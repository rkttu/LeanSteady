using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>A PostgreSQL instance running in its own temporary LeanSteady guest.</summary>
public sealed class LeanSteadyPostgresResource : ExecutableResource, IResourceWithConnectionString
{
    internal const string EndpointName = "sql";
    internal const string DefaultDatabase = "postgres";
    internal const string DefaultUsername = "postgres";

    internal LeanSteadyPostgresResource(string name, string runner, ParameterResource password)
        : base(name, runner, Path.GetDirectoryName(runner)!)
    {
        PrimaryEndpoint = new EndpointReference(this, EndpointName);
        ConnectionStringExpression = ReferenceExpression.Create(
            $"Host=127.0.0.1;Port={PrimaryEndpoint.Property(EndpointProperty.Port)};Database={DefaultDatabase};Username={DefaultUsername};Password={password};SSL Mode=Disable");
    }

    /// <summary>Gets the dynamically allocated TCP endpoint.</summary>
    public EndpointReference PrimaryEndpoint { get; }

    /// <summary>Gets the Npgsql connection string expression for this session.</summary>
    public ReferenceExpression ConnectionStringExpression { get; }
}
