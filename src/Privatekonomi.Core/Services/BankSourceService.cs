using Microsoft.EntityFrameworkCore;
using Privatekonomi.Core.Data;
using Privatekonomi.Core.Models;

namespace Privatekonomi.Core.Services;

public class BankSourceService : IBankSourceService
{
    private readonly PrivatekonomyContext _context;
    private readonly ICurrentUserService? _currentUserService;

    public BankSourceService(PrivatekonomyContext context, ICurrentUserService? currentUserService = null)
    {
        _context = context;
        _currentUserService = currentUserService;
    }

    private IQueryable<BankSource> ApplyOwnershipFilter(IQueryable<BankSource> query)
    {
        if (_currentUserService is null)
        {
            return query;
        }

        var userId = _currentUserService.IsAuthenticated ? _currentUserService.UserId : null;
        return string.IsNullOrWhiteSpace(userId)
            ? query.Where(_ => false)
            : query.Where(b => b.UserId == userId);
    }

    public async Task<IEnumerable<BankSource>> GetAllBankSourcesAsync()
    {
        var accounts = await ApplyOwnershipFilter(_context.BankSources)
            .OrderBy(b => b.Name)
            .ToListAsync();
        return accounts.Where(IsOwner);
    }

    public async Task<BankSource?> GetBankSourceByIdAsync(int id)
    {
        var account = await ApplyOwnershipFilter(_context.BankSources)
            .FirstOrDefaultAsync(b => b.BankSourceId == id);
        return account is not null && IsOwner(account) ? account : null;
    }

    public async Task<IReadOnlyList<SharedBankAccount>> GetSharedAccountsAsync()
    {
        var userId = _currentUserService?.IsAuthenticated == true ? _currentUserService.UserId : null;
        if (string.IsNullOrWhiteSpace(userId))
            return [];

        var memberships = await _context.HouseholdMembers.AsNoTracking()
            .Where(member => member.IsActive && member.UserId == userId)
            .Select(member => new { member.HouseholdId, member.UserId })
            .ToListAsync();
        var householdIds = memberships.Where(member => member.UserId == userId)
            .Select(member => member.HouseholdId).ToArray();
        var activeOwners = await _context.HouseholdMembers.AsNoTracking()
            .Where(member => member.IsActive && member.UserId != null && householdIds.Contains(member.HouseholdId))
            .Select(member => new { member.HouseholdId, member.UserId })
            .ToListAsync();

        var accounts = await _context.BankSources.AsNoTracking()
            .Where(account => account.UserId != null && account.HouseholdId.HasValue &&
                householdIds.Contains(account.HouseholdId.Value))
            .Include(account => account.Transactions)
            .OrderBy(account => account.Name)
            .ToListAsync();
        return accounts.Where(account => !string.IsNullOrWhiteSpace(account.UserId) && account.UserId != userId &&
                activeOwners.Any(member => member.HouseholdId == account.HouseholdId && member.UserId == account.UserId))
            .Select(account => new SharedBankAccount(GetSharedName(account), account.Currency,
                account.InitialBalance + account.Transactions.Where(transaction => transaction.UserId == account.UserId)
                    .Sum(transaction => transaction.IsIncome ? transaction.Amount : -transaction.Amount)))
            .ToArray();
    }

    public async Task<BankSource> CreateBankSourceAsync(BankSource bankSource)
    {
        await EnsureCanShareAsync(bankSource.HouseholdId);
        if (_currentUserService is not null)
        {
            if (!_currentUserService.IsAuthenticated || string.IsNullOrWhiteSpace(_currentUserService.UserId))
                throw new UnauthorizedAccessException("Du måste vara inloggad för att skapa ett konto.");
            bankSource.UserId = _currentUserService.UserId;
        }
        
        _context.BankSources.Add(bankSource);
        await _context.SaveChangesAsync();
        return bankSource;
    }

    public async Task<BankSource> UpdateBankSourceAsync(BankSource bankSource)
    {
        var existingBankSource = await ApplyOwnershipFilter(_context.BankSources)
            .FirstOrDefaultAsync(b => b.BankSourceId == bankSource.BankSourceId);
        if (existingBankSource == null)
        {
            throw new InvalidOperationException($"Bank source with ID {bankSource.BankSourceId} not found");
        }

        var entry = _context.Entry(existingBankSource);
        var ownerId = entry.Property(account => account.UserId).OriginalValue;
        if (_currentUserService is not null && !string.Equals(ownerId, _currentUserService.UserId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Bank source with ID {bankSource.BankSourceId} not found");

        await EnsureCanShareAsync(bankSource.HouseholdId);

        var previousHouseholdId = entry.Property(account => account.HouseholdId).OriginalValue;
        existingBankSource.UserId = ownerId;

        existingBankSource.Name = bankSource.Name;
        existingBankSource.Color = bankSource.Color;
        existingBankSource.Logo = bankSource.Logo;
        existingBankSource.AccountType = bankSource.AccountType;
        existingBankSource.Currency = bankSource.Currency;
        existingBankSource.Institution = bankSource.Institution;
        existingBankSource.AccountNumber = bankSource.AccountNumber;
        existingBankSource.ClearingNumber = bankSource.ClearingNumber;
        existingBankSource.ChartOfAccountsCode = bankSource.ChartOfAccountsCode;
        existingBankSource.InitialBalance = bankSource.InitialBalance;
        existingBankSource.OpenedDate = bankSource.OpenedDate;
        existingBankSource.ClosedDate = bankSource.ClosedDate;
        existingBankSource.HouseholdId = bankSource.HouseholdId;
        existingBankSource.UpdatedAt = DateTime.UtcNow;

        if (previousHouseholdId != bankSource.HouseholdId)
        {
            var accountTransactions = await _context.Transactions
                .Where(transaction => transaction.BankSourceId == existingBankSource.BankSourceId)
                .ToListAsync();
            foreach (var transaction in accountTransactions.Where(transaction =>
                         transaction.UserId == existingBankSource.UserId &&
                         (bankSource.HouseholdId.HasValue || transaction.HouseholdId == previousHouseholdId)))
            {
                transaction.HouseholdId = bankSource.HouseholdId;
            }
        }

        await _context.SaveChangesAsync();
        return existingBankSource;
    }

    public async Task DeleteBankSourceAsync(int id)
    {
        var bankSource = await ApplyOwnershipFilter(_context.BankSources)
            .FirstOrDefaultAsync(b => b.BankSourceId == id);
        if (bankSource != null && IsOwner(bankSource))
        {
            _context.BankSources.Remove(bankSource);
            await _context.SaveChangesAsync();
        }
    }

    private bool IsOwner(BankSource account) =>
        _currentUserService is null || (_currentUserService.IsAuthenticated &&
            !string.IsNullOrWhiteSpace(_currentUserService.UserId) && account.UserId == _currentUserService.UserId);

    private static string GetSharedName(BankSource account)
    {
        var name = account.Name;
        if (!string.IsNullOrWhiteSpace(account.AccountNumber))
            name = name.Replace(account.AccountNumber, "••••", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(account.ClearingNumber))
            name = name.Replace(account.ClearingNumber, "••••", StringComparison.Ordinal);
        return name;
    }

    private async Task EnsureCanShareAsync(int? householdId)
    {
        if (!householdId.HasValue)
            return;

        var userId = _currentUserService?.IsAuthenticated == true ? _currentUserService.UserId : null;
        if (string.IsNullOrWhiteSpace(userId))
            throw new UnauthorizedAccessException("Du måste vara inloggad för att dela ett konto.");
        var memberIds = await _context.HouseholdMembers.AsNoTracking()
            .Where(member => member.HouseholdId == householdId && member.IsActive && member.UserId == userId)
            .Select(member => member.UserId)
            .ToListAsync();
        if (!memberIds.Contains(userId, StringComparer.Ordinal))
            throw new UnauthorizedAccessException("Endast en aktiv, kopplad hushållsmedlem kan dela kontot med hushållet.");
    }
}
