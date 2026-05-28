using System;
using System.IO;
using System.Threading.Tasks;
using Azure.AI.Projects;
using Azure.Identity;
using DotNetEnv;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RepairPlanner;
using RepairPlanner.Models;
using RepairPlanner.Services;

// Load .env file from workspace root
var envPath = Path.Combine(Directory.GetCurrentDirectory(), "..", "..", ".env");
if (File.Exists(envPath))
{
    Env.Load(envPath);
}

// Read environment variables
var projectEndpoint = Environment.GetEnvironmentVariable("AZURE_AI_PROJECT_ENDPOINT")
    ?? throw new InvalidOperationException("AZURE_AI_PROJECT_ENDPOINT environment variable is required.");

var modelDeploymentName = Environment.GetEnvironmentVariable("MODEL_DEPLOYMENT_NAME")
    ?? throw new InvalidOperationException("MODEL_DEPLOYMENT_NAME environment variable is required.");

var cosmosEndpoint = Environment.GetEnvironmentVariable("COSMOS_ENDPOINT")
    ?? throw new InvalidOperationException("COSMOS_ENDPOINT environment variable is required.");

var cosmosKey = Environment.GetEnvironmentVariable("COSMOS_KEY")
    ?? throw new InvalidOperationException("COSMOS_KEY environment variable is required.");

var cosmosDatabaseName = Environment.GetEnvironmentVariable("COSMOS_DATABASE_NAME")
    ?? throw new InvalidOperationException("COSMOS_DATABASE_NAME environment variable is required.");

// Setup dependency injection
var services = new ServiceCollection();

services.AddLogging(builder =>
    builder
        .AddConsole()
        .SetMinimumLevel(LogLevel.Information));

services.AddSingleton(_ => new AIProjectClient(
    new Uri(projectEndpoint),
    new DefaultAzureCredential()));

services.AddSingleton(new CosmosDbOptions
{
    Endpoint = cosmosEndpoint,
    Key = cosmosKey,
    DatabaseName = cosmosDatabaseName
});

services.AddSingleton<CosmosDbService>();
services.AddSingleton<IFaultMappingService, FaultMappingService>();

services.AddTransient(provider =>
    new RepairPlannerAgent(
        provider.GetRequiredService<AIProjectClient>(),
        provider.GetRequiredService<CosmosDbService>(),
        provider.GetRequiredService<IFaultMappingService>(),
        modelDeploymentName,
        provider.GetRequiredService<ILogger<RepairPlannerAgent>>()));

await using var serviceProvider = services.BuildServiceProvider();

var logger = serviceProvider.GetRequiredService<ILogger<Program>>();
var agent = serviceProvider.GetRequiredService<RepairPlannerAgent>();

try
{
    logger.LogInformation("Repair Planner Agent is starting...");

    // Register the agent with Foundry
    await agent.EnsureAgentVersionAsync();

    // Create a sample diagnosed fault
    var fault = new DiagnosedFault
    {
        Id = Guid.NewGuid().ToString("n"),
        MachineId = "machine-001",
        FaultType = "curing_temperature_excessive",
        FaultDescription = "Temperature sensor reading shows excessive heat in curing chamber. Monitored for 30 minutes with consistent high readings.",
        Severity = "high",
        Confidence = 0.92,
        DetectedAt = DateTimeOffset.UtcNow
    };

    logger.LogInformation(
        "Processing fault: {FaultType} on machine {MachineId}",
        fault.FaultType,
        fault.MachineId);

    // Plan and create work order
    var workOrder = await agent.PlanAndCreateWorkOrderAsync(fault);

    logger.LogInformation(
        "Work order created successfully. WorkOrderNumber={WorkOrderNumber}, Status={Status}",
        workOrder.WorkOrderNumber,
        workOrder.Status);

    if (!string.IsNullOrWhiteSpace(workOrder.AssignedTo))
    {
        logger.LogInformation("Assigned to technician: {AssignedTo}", workOrder.AssignedTo);
    }

    if (workOrder.Tasks.Count > 0)
    {
        logger.LogInformation("Work order contains {TaskCount} repair tasks", workOrder.Tasks.Count);
    }

    logger.LogInformation("Repair Planner Agent completed successfully.");
}
catch (Exception ex)
{
    logger.LogError(ex, "Error in Repair Planner Agent");
    Environment.Exit(1);
}
