using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Privatekonomi.Core.Data;
using Privatekonomi.Core.Models;
using Privatekonomi.Core.ML;

namespace Privatekonomi.Core.Services;

public class TransactionService : ITransactionService
{
    private readonly IDbContextFactory<PrivatekonomyContext> _contextFactory;
    private readonly ICurrentUserService? _currentUserService;
    private readonly ICategoryRuleService _categoryRuleService;
    private readonly IAuditLogService _auditLogService;
    private readonly ITransactionMLService? _mlService;
    private readonly IRoundUpService? _roundUpService;
    private readonly ILogger<TransactionService>? _logger;

    public TransactionService(
        IDbContextFactory<PrivatekonomyContext> contextFactory,
        ICategoryRuleService categoryRuleService,
        IAuditLogService auditLogService,
        ICurrentUserService? currentUserService = null,
        ITransactionMLService? mlService = null,
        IRoundUpService? roundUpService = null,
        ILogger<TransactionService>? logger = null)
    {
        _contextFactory = contextFactory;
        _currentUserService = currentUserService;
        _categoryRuleService = categoryRuleService;
        _auditLogService = auditLogService;
        _mlService = mlService;
        _roundUpService = roundUpService;
        _logger = logger;
    }

    public async Task<IEnumerable<Transaction>> GetAllTransactionsAsync()
    {
        using var context = _contextFactory.CreateDbContext();
        var query = context.Transactions
            .Include(t => t.BankSource)
            .Include(t => t.TransactionCategories)
            .ThenInclude(tc => tc.Category)
            .Include(t => t.Household)
            .Include(t => t.Receipts)
            .AsQueryable();

        query = ApplyOwnershipFilter(query);

        return await query.OrderByDescending(t => t.Date).ToListAsync();
    }

    public async Task<(List<Transaction> Transactions, int TotalCount)> GetTransactionsPageAsync(
        int? accountId,
        DateTime? startDate,
        DateTime? endDate,
        int? categoryId,
        int? householdId,
        int page,
        int perPage)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perPage);

        var offset = ((long)page - 1) * perPage;
        if (offset > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(page));
        }

        using var context = _contextFactory.CreateDbContext();
        var query = context.Transactions.AsNoTracking().AsQueryable();

        query = ApplyOwnershipFilter(query);

        if (accountId.HasValue)
        {
            query = query.Where(t => t.BankSourceId == accountId.Value);
        }

        if (startDate.HasValue)
        {
            query = query.Where(t => t.Date >= startDate.Value.Date);
        }

        if (endDate.HasValue)
        {
            query = query.Where(t => t.Date <= endDate.Value.Date);
        }

        if (categoryId.HasValue)
        {
            query = query.Where(t => t.TransactionCategories.Any(tc => tc.CategoryId == categoryId.Value));
        }

        if (householdId.HasValue)
        {
            query = query.Where(t => t.HouseholdId == householdId.Value);
        }

        var totalCount = await query.CountAsync();
        var transactions = await query
            .Include(t => t.BankSource)
            .Include(t => t.TransactionCategories)
                .ThenInclude(tc => tc.Category)
            .Include(t => t.Household)
            .Include(t => t.Receipts)
            .OrderByDescending(t => t.Date)
            .ThenByDescending(t => t.TransactionId)
            .Skip((int)offset)
            .Take(perPage)
            .ToListAsync();

        return (transactions, totalCount);
    }

    public async Task<Transaction?> GetTransactionByIdAsync(int id)
    {
        using var context = _contextFactory.CreateDbContext();
        var query = context.Transactions
            .Include(t => t.BankSource)
            .Include(t => t.TransactionCategories)
            .ThenInclude(tc => tc.Category)
            .Include(t => t.Household)
            .Include(t => t.Receipts)
            .AsQueryable();

        var transaction = await ApplyOwnershipFilter(query).FirstOrDefaultAsync(t => t.TransactionId == id);
        return transaction is not null && CanAccess(transaction) ? transaction : null;
    }

    public async Task<Transaction> CreateTransactionAsync(Transaction transaction)
    {
        using var context = _contextFactory.CreateDbContext();
        // Set audit fields
        transaction.CreatedAt = DateTime.UtcNow;
        
        var userId = CurrentUserId;
        if (string.IsNullOrWhiteSpace(userId))
            throw new UnauthorizedAccessException("Du måste vara inloggad för att skapa en transaktion.");
        transaction.UserId = userId;

        if (!await CanLinkHouseholdAsync(context, transaction.HouseholdId))
            throw new UnauthorizedAccessException("Du är inte aktiv medlem i det valda hushållet.");

        if (transaction.BankSourceId.HasValue)
        {
            var account = await context.BankSources.AsNoTracking()
                .FirstOrDefaultAsync(account => account.BankSourceId == transaction.BankSourceId);
            if (account is null || !string.Equals(account.UserId, userId, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Du kan bara använda dina egna konton för nya transaktioner.");

            if (account.HouseholdId.HasValue && await CanLinkHouseholdAsync(context, account.HouseholdId))
                transaction.HouseholdId = account.HouseholdId;
        }

        if (transaction.PocketId.HasValue)
        {
            var pocketOwner = await context.Pockets.AsNoTracking()
                .Where(pocket => pocket.PocketId == transaction.PocketId)
                .Select(pocket => pocket.UserId)
                .FirstOrDefaultAsync();
            if (!string.Equals(pocketOwner, userId, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Du kan bara använda dina egna sparfickor för nya transaktioner.");
        }

        // Auto-categorize based on ML, rules, or similar descriptions if no categories assigned
        if (!transaction.TransactionCategories.Any())
        {
            Category? suggestedCategory = null;
            
            // First try ML-based categorization if available
            if (_mlService != null && !string.IsNullOrEmpty(transaction.UserId))
            {
                var mlPrediction = await _mlService.PredictCategoryAsync(transaction, transaction.UserId);
                
                // Use ML prediction if confidence is high enough
                if (mlPrediction != null && !mlPrediction.IsUncertain)
                {
                    suggestedCategory = await context.Categories
                        .FirstOrDefaultAsync(c => c.Name == mlPrediction.Category);
                }
            }
            
            // Fall back to rule-based categorization
            if (suggestedCategory == null)
            {
                var ruleCategoryId = await _categoryRuleService.ApplyCategoryRulesAsync(
                    transaction.Description, 
                    transaction.Payee,
                    amount: transaction.Amount);
                
                if (ruleCategoryId.HasValue)
                {
                    suggestedCategory = await context.Categories.FindAsync(ruleCategoryId.Value);
                }
                else
                {
                    // Fall back to similarity-based categorization
                    suggestedCategory = await SuggestCategoryAsync(transaction.Description, context);
                }
            }
            
            if (suggestedCategory != null)
            {
                transaction.TransactionCategories.Add(new TransactionCategory
                {
                    CategoryId = suggestedCategory.CategoryId,
                    Amount = transaction.Amount
                });
                transaction.IsInternalTransfer = suggestedCategory.IsInternalTransferCategory;
            }
        }

        if (transaction.TransactionCategories.Any(tc => tc.Category?.IsInternalTransferCategory == true))
        {
            transaction.IsInternalTransfer = true;
        }

        context.Transactions.Add(transaction);
        await context.SaveChangesAsync();
        
        // Process round-up if service is available
        if (_roundUpService != null)
        {
            try
            {
                if (transaction.IsIncome)
                {
                    // Process salary auto-save for income transactions
                    await _roundUpService.ProcessSalaryAutoSaveAsync(transaction.TransactionId);
                }
                else
                {
                    // Process round-up for expense transactions
                    await _roundUpService.ProcessRoundUpForTransactionAsync(transaction.TransactionId);
                }
            }
            catch (Exception ex)
            {
                // Log error but don't fail transaction creation
                _logger?.LogWarning(ex, "Failed to process round-up for transaction {TransactionId}", transaction.TransactionId);
            }
        }
        
        return transaction;
    }

    public async Task<Transaction> UpdateTransactionAsync(
        Transaction transaction,
        bool allowImportedAmountChange = false)
    {
        using var context = _contextFactory.CreateDbContext();
        var existingTransaction = await context.Transactions
            .FirstOrDefaultAsync(t => t.TransactionId == transaction.TransactionId);
        if (existingTransaction == null || !CanAccess(existingTransaction))
        {
            throw new InvalidOperationException($"Transaction with ID {transaction.TransactionId} not found");
        }

        if (existingTransaction.HouseholdId != transaction.HouseholdId &&
            !await CanLinkHouseholdAsync(context, transaction.HouseholdId))
            throw new UnauthorizedAccessException("Du är inte aktiv medlem i det valda hushållet.");

        if (existingTransaction.Imported && existingTransaction.Amount != transaction.Amount && !allowImportedAmountChange)
        {
            throw new InvalidOperationException(
                $"Transaction {transaction.TransactionId} is imported and its amount is locked. Explicitly unlock it before changing the amount.");
        }

        existingTransaction.Description = transaction.Description;
        existingTransaction.Amount = transaction.Amount;
        existingTransaction.Date = transaction.Date;
        existingTransaction.IsIncome = transaction.IsIncome;
        existingTransaction.IsInternalTransfer = transaction.IsInternalTransfer;
        existingTransaction.HouseholdId = transaction.HouseholdId;
        existingTransaction.Currency = transaction.Currency;
        existingTransaction.Payee = transaction.Payee;
        existingTransaction.Tags = transaction.Tags;
        existingTransaction.Notes = transaction.Notes;
        existingTransaction.PaymentMethod = transaction.PaymentMethod;
        existingTransaction.UpdatedAt = DateTime.UtcNow;
        await context.SaveChangesAsync();
        return existingTransaction;
    }

    public async Task<Transaction> UpdateTransactionWithAuditAsync(
        int id,
        decimal amount,
        DateTime transactionDate,
        string description,
        string? payee,
        string? notes,
        string? tags,
        List<(int CategoryId, decimal Amount)>? categories,
        DateTime? clientUpdatedAt,
        string? userId,
        string? ipAddress,
        bool allowImportedAmountChange = false)
    {
        using var context = _contextFactory.CreateDbContext();
        // Fetch the existing transaction with related data
        var transaction = await context.Transactions
            .Include(t => t.TransactionCategories)
            .FirstOrDefaultAsync(t => t.TransactionId == id);

        if (transaction == null || !CanAccess(transaction))
        {
            throw new InvalidOperationException($"Transaction with ID {id} not found");
        }

        // Check if transaction is locked
        if (transaction.IsLocked)
        {
            throw new InvalidOperationException($"Transaction {id} is locked and cannot be edited");
        }

        if (transaction.Imported && transaction.Amount != amount && !allowImportedAmountChange)
        {
            throw new InvalidOperationException(
                $"Transaction {id} is imported and its amount is locked. Explicitly unlock it before changing the amount.");
        }

        // Optimistic locking check
        if (clientUpdatedAt.HasValue && transaction.UpdatedAt.HasValue)
        {
            // Compare timestamps (allow small tolerance for precision differences)
            var timeDifference = Math.Abs((transaction.UpdatedAt.Value - clientUpdatedAt.Value).TotalSeconds);
            if (timeDifference > 1) // More than 1 second difference indicates concurrent modification
            {
                throw new InvalidOperationException(
                    $"Transaction {id} has been modified by another user. Please refresh and try again.");
            }
        }

        // Input validation
        if (amount <= 0)
        {
            throw new ArgumentException("Amount must be greater than 0", nameof(amount));
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            throw new ArgumentException("Description is required", nameof(description));
        }

        // Create a copy of the original for audit logging
        var originalTransaction = new Transaction
        {
            TransactionId = transaction.TransactionId,
            Amount = transaction.Amount,
            Date = transaction.Date,
            Description = transaction.Description,
            Payee = transaction.Payee,
            Notes = transaction.Notes,
            Tags = transaction.Tags,
            UpdatedAt = transaction.UpdatedAt
        };

        // Update transaction fields
        transaction.Amount = amount;
        transaction.Date = transactionDate.Date;
        transaction.Description = description;
        transaction.Payee = payee;
        transaction.Notes = notes;
        transaction.Tags = tags;
        transaction.UpdatedAt = DateTime.UtcNow;

        // Update categories if provided
        if (categories != null)
        {
            // Remove existing categories
            context.TransactionCategories.RemoveRange(transaction.TransactionCategories);
            
            // Add new categories
            transaction.TransactionCategories = categories
                .Select(c => new TransactionCategory
                {
                    TransactionId = id,
                    CategoryId = c.CategoryId,
                    Amount = c.Amount
                })
                .ToList();

            var transferCategoryIds = await context.Categories
                .Where(c => c.IsInternalTransferCategory)
                .Select(c => c.CategoryId)
                .ToListAsync();
            transaction.IsInternalTransfer = categories.Any(c => transferCategoryIds.Contains(c.CategoryId));
            transaction.IsExcludedFromTotals = false;
        }

        await context.SaveChangesAsync();

        // Create audit log
        await _auditLogService.LogTransactionUpdateAsync(
            originalTransaction,
            transaction,
            _currentUserService?.UserId ?? userId,
            ipAddress);

        return transaction;
    }

    public async Task DeleteTransactionAsync(int id)
    {
        using var context = _contextFactory.CreateDbContext();
        var transaction = await context.Transactions.FindAsync(id);
        if (transaction != null && CanAccess(transaction))
        {
            context.Transactions.Remove(transaction);
            await context.SaveChangesAsync();
        }
    }

    public async Task<IEnumerable<Transaction>> GetTransactionsByDateRangeAsync(DateTime from, DateTime toDate)
    {
        using var context = _contextFactory.CreateDbContext();
        var fromDate = from.Date;
        var to = toDate.Date;
        var query = context.Transactions
            .Include(t => t.BankSource)
            .Include(t => t.TransactionCategories)
            .ThenInclude(tc => tc.Category)
            .Include(t => t.Household)
            .Where(t => t.Date >= fromDate && t.Date <= to)
            .AsQueryable();

        query = ApplyOwnershipFilter(query);

        return await query.OrderByDescending(t => t.Date).ToListAsync();
    }

    private async Task<Category?> SuggestCategoryAsync(string description, PrivatekonomyContext? contextOverride = null)
    {
        var context = contextOverride ?? _contextFactory.CreateDbContext();
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var prefixLength = Math.Min(3, description.Length);
        var prefix = description[..prefixLength];

        // Find similar transactions and suggest the most common category
        var query = context.Transactions
            .Include(t => t.TransactionCategories)
            .ThenInclude(tc => tc.Category)
            .Where(t => t.Description != null && EF.Functions.Like(t.Description, $"%{prefix}%"))
            .AsQueryable();

        query = ApplyOwnershipFilter(query);

        var similarTransactions = await query.ToListAsync();

        if (similarTransactions.Any())
        {
            var mostCommonCategory = similarTransactions
                .SelectMany(t => t.TransactionCategories)
                .GroupBy(tc => tc.CategoryId)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();

            if (mostCommonCategory != null)
            {
                return await context.Categories.FindAsync(mostCommonCategory.Key);
            }
        }

        return null;
    }

    public async Task<IEnumerable<Transaction>> GetUnmappedTransactionsAsync()
    {
        using var context = _contextFactory.CreateDbContext();
        var query = context.Transactions
            .Include(t => t.BankSource)
            .Include(t => t.TransactionCategories)
            .ThenInclude(tc => tc.Category)
            .Include(t => t.Household)
            .Where(t => !t.TransactionCategories.Any())
            .AsQueryable();

        query = ApplyOwnershipFilter(query);

        return await query.OrderByDescending(t => t.Date).ToListAsync();
    }

    public async Task UpdateTransactionCategoriesAsync(
        int transactionId,
        List<TransactionCategory> categories,
        bool isExcludedFromTotals = false)
    {
        using var context = _contextFactory.CreateDbContext();
        var transaction = await context.Transactions
            .Include(t => t.TransactionCategories)
            .FirstOrDefaultAsync(t => t.TransactionId == transactionId);

        if (transaction == null || !CanAccess(transaction))
        {
            throw new ArgumentException($"Transaction with ID {transactionId} not found");
        }

        // Remove existing categories
        context.TransactionCategories.RemoveRange(transaction.TransactionCategories);

        // Add new categories
        foreach (var category in categories)
        {
            category.TransactionId = transactionId;
            context.TransactionCategories.Add(category);
        }

        var transferCategoryIds = await context.Categories
            .Where(c => c.IsInternalTransferCategory)
            .Select(c => c.CategoryId)
            .ToListAsync();
        transaction.IsInternalTransfer = categories.Any(c => transferCategoryIds.Contains(c.CategoryId));
        transaction.IsExcludedFromTotals = isExcludedFromTotals;

        await context.SaveChangesAsync();
    }

    public async Task<IEnumerable<Transaction>> GetTransactionsByHouseholdAsync(int householdId)
    {
        using var context = _contextFactory.CreateDbContext();
        var query = context.Transactions
            .Include(t => t.BankSource)
            .Include(t => t.TransactionCategories)
            .ThenInclude(tc => tc.Category)
            .Include(t => t.Household)
            .Where(t => t.HouseholdId == householdId)
            .AsQueryable();

        query = ApplyOwnershipFilter(query);

        return await query.OrderByDescending(t => t.Date).ToListAsync();
    }

    public async Task<IEnumerable<Transaction>> GetTransactionsByHouseholdAndDateRangeAsync(int householdId, DateTime from, DateTime toDate)
    {
        using var context = _contextFactory.CreateDbContext();
        var fromDate = from.Date;
        var to = toDate.Date;
        var query = context.Transactions
            .Include(t => t.BankSource)
            .Include(t => t.TransactionCategories)
            .ThenInclude(tc => tc.Category)
            .Include(t => t.Household)
            .Where(t => t.HouseholdId == householdId && t.Date >= fromDate && t.Date <= to)
            .AsQueryable();

        query = ApplyOwnershipFilter(query);

        return await query.OrderByDescending(t => t.Date).ToListAsync();
    }

    public async Task<BulkOperationResult> BulkDeleteTransactionsAsync(List<int> transactionIds)
    {
        using var context = _contextFactory.CreateDbContext();
        var result = new BulkOperationResult
        {
            TotalCount = transactionIds.Count,
            OperationType = "Delete",
            OperationId = Guid.NewGuid().ToString()
        };

        foreach (var id in transactionIds)
        {
            try
            {
                var transaction = await context.Transactions.FindAsync(id);
                if (transaction == null)
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} not found");
                    continue;
                }

                // Check if transaction is locked
                if (transaction.IsLocked)
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} is locked and cannot be deleted");
                    continue;
                }

                if (!CanAccess(transaction))
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} does not belong to current user");
                    continue;
                }

                context.Transactions.Remove(transaction);
                result.SuccessCount++;
                result.SuccessfulIds.Add(id);
            }
            catch (Exception ex)
            {
                result.FailureCount++;
                result.FailedIds.Add(id);
                result.Errors.Add($"Error deleting transaction {id}: {ex.Message}");
            }
        }

        if (result.SuccessCount > 0)
        {
            await context.SaveChangesAsync();
        }

        return result;
    }

    public async Task<BulkOperationResult> BulkCategorizeTransactionsAsync(
        List<int> transactionIds, 
        List<(int CategoryId, decimal? Amount)> categories)
    {
        using var context = _contextFactory.CreateDbContext();
        var result = new BulkOperationResult
        {
            TotalCount = transactionIds.Count,
            OperationType = "Categorize",
            OperationId = Guid.NewGuid().ToString()
        };

        // Validate categories exist
        var categoryIds = categories.Select(c => c.CategoryId).Distinct().ToList();
        var existingCategories = await context.Categories
            .Where(c => categoryIds.Contains(c.CategoryId))
            .Select(c => c.CategoryId)
            .ToListAsync();

        var invalidCategoryIds = categoryIds.Except(existingCategories).ToList();
        if (invalidCategoryIds.Any())
        {
            result.Errors.Add($"Invalid category IDs: {string.Join(", ", invalidCategoryIds)}");
            return result;
        }

        foreach (var id in transactionIds)
        {
            try
            {
                var transaction = await context.Transactions
                    .Include(t => t.TransactionCategories)
                    .FirstOrDefaultAsync(t => t.TransactionId == id);

                if (transaction == null)
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} not found");
                    continue;
                }

                // Check if transaction is locked
                if (transaction.IsLocked)
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} is locked and cannot be edited");
                    continue;
                }

                if (!CanAccess(transaction))
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} does not belong to current user");
                    continue;
                }

                // Remove existing categories
                context.TransactionCategories.RemoveRange(transaction.TransactionCategories);

                // Add new categories
                foreach (var category in categories)
                {
                    var amount = category.Amount ?? transaction.Amount;
                    context.TransactionCategories.Add(new TransactionCategory
                    {
                        TransactionId = id,
                        CategoryId = category.CategoryId,
                        Amount = amount
                    });
                }

                var transferCategoryIds = await context.Categories
                    .Where(c => c.IsInternalTransferCategory)
                    .Select(c => c.CategoryId)
                    .ToListAsync();
                transaction.IsInternalTransfer = categories.Any(c => transferCategoryIds.Contains(c.CategoryId));
                transaction.UpdatedAt = DateTime.UtcNow;
                result.SuccessCount++;
                result.SuccessfulIds.Add(id);
            }
            catch (Exception ex)
            {
                result.FailureCount++;
                result.FailedIds.Add(id);
                result.Errors.Add($"Error categorizing transaction {id}: {ex.Message}");
            }
        }

        if (result.SuccessCount > 0)
        {
            await context.SaveChangesAsync();
        }

        return result;
    }

    public async Task<BulkOperationResult> BulkLinkToHouseholdAsync(List<int> transactionIds, int? householdId)
    {
        using var context = _contextFactory.CreateDbContext();
        var result = new BulkOperationResult
        {
            TotalCount = transactionIds.Count,
            OperationType = "LinkHousehold",
            OperationId = Guid.NewGuid().ToString()
        };

        // Validate household exists if provided
        if (householdId.HasValue)
        {
            var householdExists = await context.Households.AnyAsync(h => h.HouseholdId == householdId.Value);
            if (!householdExists || !await CanLinkHouseholdAsync(context, householdId))
            {
                result.Errors.Add($"Household {householdId.Value} not found");
                return result;
            }
        }

        foreach (var id in transactionIds)
        {
            try
            {
                var transaction = await context.Transactions.FindAsync(id);
                if (transaction == null)
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} not found");
                    continue;
                }

                // Check if transaction is locked
                if (transaction.IsLocked)
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} is locked and cannot be edited");
                    continue;
                }

                if (!CanAccess(transaction))
                {
                    result.FailureCount++;
                    result.FailedIds.Add(id);
                    result.Errors.Add($"Transaction {id} does not belong to current user");
                    continue;
                }

                transaction.HouseholdId = householdId;
                transaction.UpdatedAt = DateTime.UtcNow;
                result.SuccessCount++;
                result.SuccessfulIds.Add(id);
            }
            catch (Exception ex)
            {
                result.FailureCount++;
                result.FailedIds.Add(id);
                result.Errors.Add($"Error linking transaction {id} to household: {ex.Message}");
            }
        }

        if (result.SuccessCount > 0)
        {
            await context.SaveChangesAsync();
        }

        return result;
    }

    public async Task<BulkOperationSnapshot> CreateOperationSnapshotAsync(
        List<int> transactionIds, 
        BulkOperationType operationType)
    {
        using var context = _contextFactory.CreateDbContext();
        var snapshot = new BulkOperationSnapshot
        {
            OperationType = operationType,
            AffectedTransactionIds = transactionIds,
            UserId = _currentUserService?.UserId
        };

        var transactions = await context.Transactions
            .Include(t => t.TransactionCategories)
            .Where(t => transactionIds.Contains(t.TransactionId))
            .ToListAsync();

        snapshot.TransactionSnapshots = transactions.Where(CanAccess).Select(t => new TransactionSnapshot
        {
            TransactionId = t.TransactionId,
            HouseholdId = t.HouseholdId,
            CategoryIds = t.TransactionCategories.Select(tc => tc.CategoryId).ToList(),
            CategoryAmounts = t.TransactionCategories.Select(tc => tc.Amount).ToList(),
            IsInternalTransfer = t.IsInternalTransfer,
            IsExcludedFromTotals = t.IsExcludedFromTotals
        }).ToList();

        return snapshot;
    }

    public async Task<BulkOperationResult> UndoBulkOperationAsync(BulkOperationSnapshot snapshot)
    {
        using var context = _contextFactory.CreateDbContext();
        var result = new BulkOperationResult
        {
            TotalCount = snapshot.AffectedTransactionIds.Count,
            OperationType = $"Undo{snapshot.OperationType}",
            OperationId = Guid.NewGuid().ToString()
        };

        switch (snapshot.OperationType)
        {
            case BulkOperationType.Delete:
                // Cannot undo deletions - transactions are gone
                result.Errors.Add("Cannot undo delete operations - data has been permanently removed");
                result.FailureCount = snapshot.AffectedTransactionIds.Count;
                result.FailedIds.AddRange(snapshot.AffectedTransactionIds);
                break;

            case BulkOperationType.Categorize:
            case BulkOperationType.UpdateCategories:
                await UndoCategorizeAsync(snapshot, result, context);
                break;

            case BulkOperationType.LinkHousehold:
                await UndoLinkHouseholdAsync(snapshot, result, context);
                break;

            default:
                result.Errors.Add($"Unknown operation type: {snapshot.OperationType}");
                result.FailureCount = snapshot.AffectedTransactionIds.Count;
                result.FailedIds.AddRange(snapshot.AffectedTransactionIds);
                break;
        }

        return result;
    }

    private async Task UndoCategorizeAsync(BulkOperationSnapshot snapshot, BulkOperationResult result, PrivatekonomyContext context)
    {
        if (snapshot.TransactionSnapshots == null)
        {
            result.Errors.Add("No snapshot data available for undo");
            result.FailureCount = snapshot.AffectedTransactionIds.Count;
            result.FailedIds.AddRange(snapshot.AffectedTransactionIds);
            return;
        }

        foreach (var txSnapshot in snapshot.TransactionSnapshots)
        {
            try
            {
                var transaction = await context.Transactions
                    .Include(t => t.TransactionCategories)
                    .FirstOrDefaultAsync(t => t.TransactionId == txSnapshot.TransactionId);

                if (transaction == null || !CanAccess(transaction))
                {
                    result.FailureCount++;
                    result.FailedIds.Add(txSnapshot.TransactionId);
                    result.Errors.Add($"Transaction {txSnapshot.TransactionId} not found");
                    continue;
                }

                // Remove current categories
                context.TransactionCategories.RemoveRange(transaction.TransactionCategories);

                // Restore original categories
                for (int i = 0; i < txSnapshot.CategoryIds.Count; i++)
                {
                    context.TransactionCategories.Add(new TransactionCategory
                    {
                        TransactionId = txSnapshot.TransactionId,
                        CategoryId = txSnapshot.CategoryIds[i],
                        Amount = txSnapshot.CategoryAmounts[i]
                    });
                }

                transaction.IsInternalTransfer = txSnapshot.IsInternalTransfer;
                transaction.IsExcludedFromTotals = txSnapshot.IsExcludedFromTotals;
                transaction.UpdatedAt = DateTime.UtcNow;
                result.SuccessCount++;
                result.SuccessfulIds.Add(txSnapshot.TransactionId);
            }
            catch (Exception ex)
            {
                result.FailureCount++;
                result.FailedIds.Add(txSnapshot.TransactionId);
                result.Errors.Add($"Error undoing categorization for transaction {txSnapshot.TransactionId}: {ex.Message}");
            }
        }

        if (result.SuccessCount > 0)
        {
            await context.SaveChangesAsync();
        }
    }

    private async Task UndoLinkHouseholdAsync(BulkOperationSnapshot snapshot, BulkOperationResult result, PrivatekonomyContext context)
    {
        if (snapshot.TransactionSnapshots == null)
        {
            result.Errors.Add("No snapshot data available for undo");
            result.FailureCount = snapshot.AffectedTransactionIds.Count;
            result.FailedIds.AddRange(snapshot.AffectedTransactionIds);
            return;
        }

        foreach (var txSnapshot in snapshot.TransactionSnapshots)
        {
            try
            {
                var transaction = await context.Transactions.FindAsync(txSnapshot.TransactionId);
                if (transaction == null || !CanAccess(transaction) ||
                    !await CanLinkHouseholdAsync(context, txSnapshot.HouseholdId))
                {
                    result.FailureCount++;
                    result.FailedIds.Add(txSnapshot.TransactionId);
                    result.Errors.Add($"Transaction {txSnapshot.TransactionId} not found");
                    continue;
                }

                transaction.HouseholdId = txSnapshot.HouseholdId;
                transaction.UpdatedAt = DateTime.UtcNow;
                result.SuccessCount++;
                result.SuccessfulIds.Add(txSnapshot.TransactionId);
            }
            catch (Exception ex)
            {
                result.FailureCount++;
                result.FailedIds.Add(txSnapshot.TransactionId);
                result.Errors.Add($"Error undoing household link for transaction {txSnapshot.TransactionId}: {ex.Message}");
            }
        }

        if (result.SuccessCount > 0)
        {
            await context.SaveChangesAsync();
        }
    }

    private string? CurrentUserId =>
        _currentUserService?.IsAuthenticated == true ? _currentUserService.UserId : null;

    private IQueryable<Transaction> ApplyOwnershipFilter(IQueryable<Transaction> query)
    {
        if (_currentUserService is null)
            return query;

        var userId = CurrentUserId;
        return string.IsNullOrWhiteSpace(userId) ? query.Where(_ => false) : query.Where(t => t.UserId == userId);
    }

    private bool CanAccess(Transaction transaction)
    {
        var userId = CurrentUserId;
        return _currentUserService is null || (!string.IsNullOrWhiteSpace(userId) &&
            string.Equals(transaction.UserId, userId, StringComparison.Ordinal));
    }

    private async Task<bool> CanLinkHouseholdAsync(PrivatekonomyContext context, int? householdId)
    {
        if (!householdId.HasValue || _currentUserService is null)
            return true;

        var userId = CurrentUserId;
        if (string.IsNullOrWhiteSpace(userId))
            return false;

        var memberIds = await context.HouseholdMembers
            .Where(member => member.HouseholdId == householdId && member.IsActive && member.UserId == userId)
            .Select(member => member.UserId)
            .ToListAsync();
        return memberIds.Contains(userId, StringComparer.Ordinal);
    }
}
