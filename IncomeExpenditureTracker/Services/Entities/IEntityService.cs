using System.Collections.Generic;
using System.Threading.Tasks;
using System.Data;
using IncomeExpenditureTracker.Models;
using System.Threading;
namespace IncomeExpenditureTracker.Services.Entities;

// Interface for managing entities (e.g., banks, financial institutions) in the system.
// Provides methods to get or create entities, retrieve all entities, update an entity, and delete an entity.
// This service abstracts the data access layer for entities, allowing for easier testing and separation of concerns.

public interface IEntityService
{
    // IEntityService.cs
    Task<int> GetOrCreateEntity(string name, string? country = null, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default);
    Task<List<Entity>> GetAllEntities(CancellationToken ct = default);
    Task UpdateEntity(Entity entity, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default);
    Task DeleteEntity(int entityId, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default);
    Task<List<string>> SearchEntityNamesAsync(string query, CancellationToken ct = default);

    /// <summary>
    /// Evaluates if the Entity has any linked Accounts to enforce structural hard blocks.
    /// </summary>
    Task<bool> HasChildAccountsAsync(int entityId, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default);
}