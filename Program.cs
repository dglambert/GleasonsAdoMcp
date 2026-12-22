using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using GleasonsAdoMcp.Services;
using OpenTelemetry;

var builder = FunctionsApplication.CreateBuilder(args);

builder.Services.AddHttpClient<AdoClient>(client =>
{
    var orgUrl = Environment.GetEnvironmentVariable("ADO_ORG_URL")
                 ?? throw new InvalidOperationException("ADO_ORG_URL is required.");
    var pat = Environment.GetEnvironmentVariable("ADO_PAT")
              ?? throw new InvalidOperationException("ADO_PAT is required.");
    var auth = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($":{pat}"));

    client.BaseAddress = new Uri(orgUrl.TrimEnd('/') + "/");
    client.DefaultRequestHeaders.Authorization =
        new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", auth);
});

builder.ConfigureFunctionsWebApplication();

if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING")))
{
    builder.Services.AddOpenTelemetry()
        .UseFunctionsWorkerDefaults()
        .UseAzureMonitorExporter();
}

builder.Build().Run();









