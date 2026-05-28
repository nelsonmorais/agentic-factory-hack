using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Azure.AI.Projects;
using Azure.AI.Projects.OpenAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using RepairPlanner.Models;
using RepairPlanner.Services;

namespace RepairPlanner;

public sealed class RepairPlannerAgent
{
    private const string AgentName = "RepairPlannerAgent";
    private const string AgentInstructions = """
        You are a Repair Planner Agent for tire manufacturing equipment.
        Your responsibility is to generate a comprehensive repair plan with tasks, timeline, and resource allocation.
        
        Return the response as valid JSON matching the WorkOrder schema.
        
        Output JSON with these fields:
        - workOrderNumber: string (e.g., "WO-2024-001")
        - machineId: string
        - title: string (short description)
        - description: string (detailed description)
        - type: "corrective" | "preventive" | "emergency"
        - priority: "critical" | "high" | "medium" | "low"
        - status: "open" | "scheduled" | "in_progress" | "completed"
        - assignedTo: string (technician id or null)
        - notes: string (optional)
        - estimatedDuration: integer (minutes, e.g. 60 not "60 minutes")
        - partsUsed: [{ partNumber, quantity }]
        - tasks: [{ sequence, title, description, estimatedDurationMinutes (integer), requiredSkills, safetyNotes }]
        
        IMPORTANT: All duration fields must be integers representing minutes (e.g. 90), not strings.
        
        Rules:
        - Assign the most qualified available technician based on skills
        - Include only relevant parts; empty array if none needed
        - Tasks must be ordered sequentially and actionable
        - Validate that assigned technician has required skills for all tasks
        """;

    private readonly AIProjectClient _projectClient;
    private readonly CosmosDbService _cosmosDb;
    private readonly IFaultMappingService _faultMapping;
    private readonly string _modelDeploymentName;
    private readonly ILogger<RepairPlannerAgent> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        WriteIndented = false
    };

    public RepairPlannerAgent(
        AIProjectClient projectClient,
        CosmosDbService cosmosDb,
        IFaultMappingService faultMapping,
        string modelDeploymentName,
        ILogger<RepairPlannerAgent> logger)
    {
        _projectClient = projectClient ?? throw new ArgumentNullException(nameof(projectClient));
        _cosmosDb = cosmosDb ?? throw new ArgumentNullException(nameof(cosmosDb));
        _faultMapping = faultMapping ?? throw new ArgumentNullException(nameof(faultMapping));
        _modelDeploymentName = modelDeploymentName ?? throw new ArgumentNullException(nameof(modelDeploymentName));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task EnsureAgentVersionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation("Registering or updating agent '{AgentName}'", AgentName);

            var definition = new PromptAgentDefinition(model: _modelDeploymentName)
            {
                Instructions = AgentInstructions
            };

            await _projectClient.Agents.CreateAgentVersionAsync(
                AgentName,
                new AgentVersionCreationOptions(definition),
                cancellationToken);

            _logger.LogInformation("Agent '{AgentName}' registered successfully", AgentName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error registering agent '{AgentName}'", AgentName);
            throw;
        }
    }

    public async Task<WorkOrder> PlanAndCreateWorkOrderAsync(
        DiagnosedFault fault,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fault);

        try
        {
            _logger.LogInformation(
                "Planning repair for fault '{FaultType}' on machine '{MachineId}'",
                fault.FaultType,
                fault.MachineId);

            // 1. Get required skills and parts from mapping
            var requiredSkills = _faultMapping.GetRequiredSkills(fault.FaultType);
            var requiredPartNumbers = _faultMapping.GetRequiredParts(fault.FaultType);

            _logger.LogInformation(
                "Fault '{FaultType}' requires {SkillCount} skills and {PartCount} parts",
                fault.FaultType,
                requiredSkills.Count,
                requiredPartNumbers.Count);

            // 2. Query available technicians and parts from Cosmos DB
            var availableTechnicians = await _cosmosDb.GetAvailableTechniciansWithSkillsAsync(
                requiredSkills,
                cancellationToken);

            var availableParts = await _cosmosDb.GetPartsByPartNumbersAsync(
                requiredPartNumbers,
                cancellationToken);

            _logger.LogInformation(
                "Found {TechnicianCount} available technicians and {PartCount} parts in inventory",
                availableTechnicians.Count,
                availableParts.Count);

            // 3. Build grounded context for the agent
            var technicianContext = FormatTechniciansForPrompt(availableTechnicians);
            var partsContext = FormatPartsForPrompt(availableParts);

            var userPrompt = $"""
                Diagnose and plan repair for this equipment fault:
                
                Machine ID: {fault.MachineId}
                Fault Type: {fault.FaultType}
                Fault Description: {fault.FaultDescription}
                Severity: {fault.Severity}
                Confidence: {fault.Confidence:P}
                
                Available Technicians:
                {technicianContext}
                
                Available Parts:
                {partsContext}
                
                Generate a comprehensive work order with repair tasks and resource allocation.
                """;

            // 4. Invoke the Foundry Prompt Agent
            _logger.LogInformation("Invoking Foundry agent '{AgentName}' for planning", AgentName);

            var agent = _projectClient.GetAIAgent(name: AgentName);
            var response = await agent.RunAsync(userPrompt, thread: null, options: null, cancellationToken: cancellationToken);
            var agentResponse = response.Text ?? "";

            _logger.LogInformation("Agent completed planning. Response length: {ResponseLength} chars", agentResponse.Length);

            // 5. Parse the JSON response to WorkOrder
            var workOrder = ParseAgentResponse(agentResponse);
            workOrder.MachineId = fault.MachineId;
            workOrder.FaultType = fault.FaultType;

            // 6. Apply defaults and populate references
            ApplyWorkOrderDefaults(workOrder, availableTechnicians, availableParts);

            // 7. Save to Cosmos DB
            var savedWorkOrder = await _cosmosDb.CreateWorkOrderAsync(workOrder, cancellationToken);

            _logger.LogInformation(
                "Work order created and saved. Id={WorkOrderId}, WorkOrderNumber={WorkOrderNumber}",
                savedWorkOrder.Id,
                savedWorkOrder.WorkOrderNumber);

            return savedWorkOrder;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error planning repair for fault '{FaultType}' on machine '{MachineId}'",
                fault.FaultType,
                fault.MachineId);
            throw;
        }
    }

    private static string FormatTechniciansForPrompt(IReadOnlyList<Technician> technicians)
    {
        if (technicians.Count == 0)
        {
            return "(No technicians currently available)";
        }

        var lines = technicians.Select(t =>
            $"- {t.Name} (ID: {t.Id}), Skills: {string.Join(", ", t.Skills)}, Assignments: {t.CurrentAssignments.Count}");

        return string.Join("\n", lines);
    }

    private static string FormatPartsForPrompt(IReadOnlyList<Part> parts)
    {
        if (parts.Count == 0)
        {
            return "(No matching parts in inventory)";
        }

        var lines = parts.Select(p =>
            $"- {p.PartNumber} ({p.Name}): {p.QuantityInStock} available, ${p.UnitCost}");

        return string.Join("\n", lines);
    }

    private static WorkOrder ParseAgentResponse(string jsonResponse)
    {
        try
        {
            // Try to extract JSON from the response (agent may wrap it in text)
            var json = ExtractJsonFromResponse(jsonResponse);

            var workOrder = JsonSerializer.Deserialize<WorkOrder>(json, JsonOptions)
                ?? throw new InvalidOperationException("Failed to deserialize work order.");

            return workOrder;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Failed to parse agent response as JSON. Response: {jsonResponse}",
                ex);
        }
    }

    private static string ExtractJsonFromResponse(string response)
    {
        // Look for JSON object patterns (starting with { and ending with })
        var startIndex = response.IndexOf('{');
        var endIndex = response.LastIndexOf('}');

        if (startIndex >= 0 && endIndex > startIndex)
        {
            return response[startIndex..(endIndex + 1)];
        }

        // If no braces found, try to use the entire response
        return response;
    }

    private static void ApplyWorkOrderDefaults(
        WorkOrder workOrder,
        IReadOnlyList<Technician> availableTechnicians,
        IReadOnlyList<Part> availableParts)
    {
        // Set defaults
        workOrder.Id ??= Guid.NewGuid().ToString("n");
        workOrder.Status ??= "open";
        workOrder.Type ??= "corrective";
        workOrder.Priority ??= "medium";
        workOrder.CreatedAt = DateTimeOffset.UtcNow;
        workOrder.WorkOrderNumber ??= GenerateWorkOrderNumber();

        // Ensure assigned technician exists in available list
        if (!string.IsNullOrWhiteSpace(workOrder.AssignedTechnician) &&
            !availableTechnicians.Any(t => t.Id == workOrder.AssignedTechnician))
        {
            workOrder.AssignedTechnician = null;
            workOrder.AssignedTo = null;
        }

        // Sync assignedTechnician and assignedTo
        if (!string.IsNullOrWhiteSpace(workOrder.AssignedTechnician) && string.IsNullOrWhiteSpace(workOrder.AssignedTo))
        {
            workOrder.AssignedTo = workOrder.AssignedTechnician;
        }

        // Map part numbers to part objects if not already done
        foreach (var part in workOrder.PartsUsed.Where(p => string.IsNullOrWhiteSpace(p.PartId)))
        {
            var partMatch = availableParts.FirstOrDefault(
                ap => ap.PartNumber == part.PartNumber);

            if (partMatch != null)
            {
                part.PartId = partMatch.Id;
                part.PartName ??= partMatch.Name;
            }
        }

        // Ensure tasks are ordered
        if (workOrder.Tasks.Count > 0)
        {
            foreach (var (task, index) in workOrder.Tasks.Select((t, i) => (t, i)))
            {
                task.Sequence = index + 1;
            }
        }

        // Calculate total estimated duration
        if (workOrder.Tasks.Count > 0 && workOrder.EstimatedDuration == 0)
        {
            workOrder.EstimatedDuration = workOrder.Tasks.Sum(t => t.EstimatedDurationMinutes);
        }
    }

    private static string GenerateWorkOrderNumber()
    {
        var timestamp = DateTimeOffset.UtcNow;
        return $"WO-{timestamp:yyyy-MM-dd}-{Guid.NewGuid().ToString("n").Substring(0, 8)}";
    }
}
