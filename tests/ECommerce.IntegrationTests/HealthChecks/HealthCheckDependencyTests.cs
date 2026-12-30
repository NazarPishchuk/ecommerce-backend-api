using System.Net;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;

namespace ECommerce.IntegrationTests.HealthChecks;

/// <summary>The real checks against a real SQL Server and RabbitMQ broker.</summary>
[Collection(SqlServerCollection.Name)]
public sealed class HealthCheckDependencyTests(SqlServerFixture sqlServer, RabbitMqFixture rabbitMq)
    : IClassFixture<RabbitMqFixture>
{
    [Fact]
    public async Task Ready_ReturnsHealthy_WhenDependenciesAreAvailable()
    {
        // Connectivity needs no schema, so no database is created for it.
        var connectionString = new SqlConnectionStringBuilder(
            sqlServer.CreateConnectionString("unused"))
        {
            InitialCatalog = "master"
        }.ConnectionString;

        await using var api = new ApiFactory(connectionString);
        using var client = api
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("RabbitMq:HostName", rabbitMq.HostName);
                builder.UseSetting("RabbitMq:Port", rabbitMq.Port.ToString());
                builder.UseSetting("RabbitMq:UserName", RabbitMqFixture.UserName);
                builder.UseSetting("RabbitMq:Password", RabbitMqFixture.Password);
            })
            .CreateClient();

        // The second request finds the RabbitMQ connection already open.
        for (var request = 1; request <= 2; request++)
        {
            var response = await client.GetAsync("/health/ready");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(
                """{"status":"Healthy","checks":{"database":"Healthy","rabbitmq":"Healthy"}}""",
                await response.Content.ReadAsStringAsync());
        }
    }
}
