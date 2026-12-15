using Privatekonomi.Core.Models;

namespace Privatekonomi.Core.Services;

public interface IBankSourceService
{
    Task<IEnumerable<BankSource>> GetAllBankSourcesAsync();
    /// <summary>Returns read-only account summaries explicitly shared with the current user's households.</summary>
    Task<IReadOnlyList<SharedBankAccount>> GetSharedAccountsAsync();
    Task<BankSource?> GetBankSourceByIdAsync(int id);
    Task<BankSource> CreateBankSourceAsync(BankSource bankSource);
    Task<BankSource> UpdateBankSourceAsync(BankSource bankSource);
    Task DeleteBankSourceAsync(int id);
}

/// <summary>A shared account summary without account numbers or private transaction details.</summary>
public sealed record SharedBankAccount(string Name, string Currency, decimal Balance);
