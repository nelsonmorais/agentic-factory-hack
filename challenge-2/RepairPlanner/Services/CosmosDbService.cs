using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using RepairPlanner.Models;

namespace RepairPlanner.Services;

public sealed class CosmosDbService : IDisposable
{
    private readonly CosmosClient _client;
    private readonly ILogger<CosmosDbService> _logger;
    private readonly Container _techniciansContainer;
    private readonly Container _partsContainer;
    private readonly Container _workOrdersContainer;

    public CosmosDbService(CosmosDbOptions options, ILogger<CosmosDbService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (string.IsNullOrWhiteSpace(options.Endpoint))
        {
            throw new ArgumentException("Cosmos endpoint is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.Key))
        {
            throw new ArgumentException("Cosmos key is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.DatabaseName))
        {
            throw new ArgumentException("Cosmos database name is required.", nameof(options));
        }

        _client = new CosmosClient(options.Endpoint, options.Key);
        var database = _client.GetDatabase(options.DatabaseName);
        _techniciansContainer = database.GetContainer(options.TechniciansContainerName);
        _partsContainer = database.GetContainer(options.PartsContainerName);
        _workOrdersContainer = database.GetContainer(options.WorkOrdersContainerName);
    }

    public async Task<IReadOnlyList<Technician>> GetAvailableTechniciansWithSkillsAsync(
        IReadOnlyList<string> requiredSkills,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var queryText = "SELECT * FROM c WHERE c.available = true";
            var queryDefinition = new QueryDefinition(queryText);

            if (requiredSkills.Count > 0)
            {
                for (var i = 0; i < requiredSkills.Count; i++)
                {
                    queryText += $" AND ARRAY_CONTAINS(c.skills, @skill{i})";
                }

                queryDefinition = new QueryDefinition(queryText);

                for (var i = 0; i < requiredSkills.Count; i++)
                {
                    queryDefinition.WithParameter($"@skill{i}", requiredSkills[i]);
                }
            }

            _logger.LogInformation(
                "Querying available technicians with {SkillCount} required skills.",
                requiredSkills.Count);

            var technicians = new List<Technician>();
            using var iterator = _techniciansContainer.GetItemQueryIterator<Technician>(
                queryDefinition,
                requestOptions: new QueryRequestOptions { MaxItemCount = 100 });

            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync(cancellationToken);
                technicians.AddRange(response.Resource);
            }

            _logger.LogInformation(
                "Retrieved {TechnicianCount} available technicians matching required skills.",
                technicians.Count);

            return technicians;
        }
        catch (CosmosException ex)
        {
            _logger.LogError(
                ex,
                "Cosmos DB error while querying technicians. StatusCode={StatusCode}",
                ex.StatusCode);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while querying technicians.");
            throw;
        }
    }

    public async Task<IReadOnlyList<Part>> GetPartsByPartNumbersAsync(
        IReadOnlyList<string> partNumbers,
        CancellationToken cancellationToken = default)
    {
        if (partNumbers.Count == 0)
        {
            return Array.Empty<Part>();
        }

        try
        {
            var normalizedPartNumbers = partNumbers
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (normalizedPartNumbers.Length == 0)
            {
                return Array.Empty<Part>();
            }

            const string queryText = "SELECT * FROM c WHERE ARRAY_CONTAINS(@partNumbers, c.partNumber)";
            var queryDefinition = new QueryDefinition(queryText)
                .WithParameter("@partNumbers", normalizedPartNumbers);

            _logger.LogInformation(
                "Querying parts inventory for {PartCount} part numbers.",
                normalizedPartNumbers.Length);

            var parts = new List<Part>();
            using var iterator = _partsContainer.GetItemQueryIterator<Part>(
                queryDefinition,
                requestOptions: new QueryRequestOptions { MaxItemCount = 100 });

            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync(cancellationToken);
                parts.AddRange(response.Resource);
            }

            _logger.LogInformation("Retrieved {FoundPartCount} parts from inventory.", parts.Count);

            return parts;
        }
        catch (CosmosException ex)
        {
            _logger.LogError(
                ex,
                "Cosmos DB error while querying parts inventory. StatusCode={StatusCode}",
                ex.StatusCode);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while querying parts inventory.");
            throw;
        }
    }

    public async Task<WorkOrder> CreateWorkOrderAsync(
        WorkOrder workOrder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workOrder);

        try
        {
            if (string.IsNullOrWhiteSpace(workOrder.Id))
            {
                workOrder.Id = Guid.NewGuid().ToString("n");
            }

            if (workOrder.CreatedAt == default)
            {
                workOrder.CreatedAt = DateTimeOffset.UtcNow;
            }

            if (string.IsNullOrWhiteSpace(workOrder.Status))
            {
                workOrder.Status = "open";
            }

            var partitionKey = new PartitionKey(workOrder.Status);
            var response = await _workOrdersContainer.UpsertItemAsync(
                workOrder,
                partitionKey,
                cancellationToken: cancellationToken);

            _logger.LogInformation(
                "Work order saved. Id={WorkOrderId}, Number={WorkOrderNumber}, RequestCharge={RequestCharge}",
                response.Resource.Id,
                response.Resource.WorkOrderNumber,
                response.RequestCharge);

            return response.Resource;
        }
        catch (CosmosException ex)
        {
            _logger.LogError(
                ex,
                "Cosmos DB error while creating work order {WorkOrderNumber}. StatusCode={StatusCode}",
                workOrder.WorkOrderNumber,
                ex.StatusCode);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while creating work order {WorkOrderNumber}.", workOrder.WorkOrderNumber);
            throw;
        }
    }

    public void Dispose()
    {
        _client.Dispose();
    }
}
