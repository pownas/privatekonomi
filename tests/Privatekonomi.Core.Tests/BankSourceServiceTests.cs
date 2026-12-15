using Microsoft.EntityFrameworkCore;
using Moq;

using Privatekonomi.Core.Data;
using Privatekonomi.Core.Models;
using Privatekonomi.Core.Services;

namespace Privatekonomi.Core.Tests;

[TestClass]
public class BankSourceServiceTests : IDisposable
{
    private readonly PrivatekonomyContext _context;
    private readonly BankSourceService _bankSourceService;
    private readonly string _testUserId = "test-user-123";

    public BankSourceServiceTests()
    {
        var options = new DbContextOptionsBuilder<PrivatekonomyContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        _context = new PrivatekonomyContext(options);
        _bankSourceService = new BankSourceService(_context);
    }

    public void Dispose()
    {
        _context?.Database.EnsureDeleted();
        _context?.Dispose();
        GC.SuppressFinalize(this);
    }

    [TestMethod]
    public async Task CreateBankSourceAsyncCreatesSuccessfully()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "Test Checking Account",
            AccountType = "checking",
            Currency = "SEK",
            CreatedAt = DateTime.UtcNow,
            UserId = _testUserId
        };

        // Act
        var result = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual("Test Checking Account", result.Name);
        Assert.AreNotEqual(0, result.BankSourceId); // Should have an ID assigned
    }

    [TestMethod]
    public async Task CreateBankSourceAsyncWithAccountNumberStoresCorrectly()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "Swedbank Lönekonto",
            AccountType = "checking",
            Currency = "SEK",
            ClearingNumber = "8327",
            AccountNumber = "123456789",
            UserId = _testUserId
        };

        // Act
        var result = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual("8327", result.ClearingNumber);
        Assert.AreEqual("123456789", result.AccountNumber);
    }

    [TestMethod]
    public async Task CreateBankSourceAsyncWithChartOfAccountsStoresCorrectly()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "Business Account",
            AccountType = "checking",
            Currency = "SEK",
            ChartOfAccountsCode = "1930",
            UserId = _testUserId
        };

        // Act
        var result = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual("1930", result.ChartOfAccountsCode);
    }

    [TestMethod]
    public async Task CreateBankSourceAsyncCreditCardAccountStoresCorrectType()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "Nordea MasterCard",
            AccountType = "credit_card",
            Currency = "SEK",
            Institution = "Nordea",
            UserId = _testUserId
        };

        // Act
        var result = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual("credit_card", result.AccountType);
        Assert.AreEqual("Nordea", result.Institution);
    }

    [TestMethod]
    public async Task CreateBankSourceAsyncPensionAccountStoresCorrectType()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "SEB Pensionssparande",
            AccountType = "pension",
            Currency = "SEK",
            UserId = _testUserId
        };

        // Act
        var result = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual("pension", result.AccountType);
    }

    [TestMethod]
    public async Task CreateBankSourceAsyncLoanAccountStoresCorrectType()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "Bolån Swedbank",
            AccountType = "loan",
            Currency = "SEK",
            UserId = _testUserId
        };

        // Act
        var result = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual("loan", result.AccountType);
    }

    [TestMethod]
    public async Task GetAllBankSourcesAsyncReturnsAllAccounts()
    {
        // Arrange
        var bankSources = new[]
        {
            new BankSource { Name = "Checking", AccountType = "checking", Currency = "SEK", UserId = _testUserId },
            new BankSource { Name = "Savings", AccountType = "savings", Currency = "SEK", UserId = _testUserId },
            new BankSource { Name = "Credit Card", AccountType = "credit_card", Currency = "SEK", UserId = _testUserId }
        };

        foreach (var bs in bankSources)
        {
            await _bankSourceService.CreateBankSourceAsync(bs);
        }

        // Act
        var result = await _bankSourceService.GetAllBankSourcesAsync();

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual(3, result.Count());
    }

    [TestMethod]
    public async Task GetBankSourceByIdAsyncReturnsCorrectAccount()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "Test Account",
            AccountType = "checking",
            Currency = "SEK",
            AccountNumber = "987654321",
            UserId = _testUserId
        };

        var created = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Act
        var result = await _bankSourceService.GetBankSourceByIdAsync(created.BankSourceId);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual("Test Account", result.Name);
        Assert.AreEqual("987654321", result.AccountNumber);
    }

    [TestMethod]
    public async Task UpdateBankSourceAsyncUpdatesAccountDetails()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "Original Name",
            AccountType = "checking",
            Currency = "SEK",
            UserId = _testUserId
        };

        var created = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Modify the account
        created.Name = "Updated Name";
        created.Color = "#123456";
        created.AccountNumber = "111222333";
        created.ChartOfAccountsCode = "1920";

        // Act
        var result = await _bankSourceService.UpdateBankSourceAsync(created);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual("Updated Name", result.Name);
        Assert.AreEqual("#123456", result.Color);
        Assert.AreEqual("111222333", result.AccountNumber);
        Assert.AreEqual("1920", result.ChartOfAccountsCode);
    }

    [TestMethod]
    public async Task UpdateBankSourceAsyncLinksAccountAndItsTransactionsToActiveHousehold()
    {
        var household = new Household
        {
            Name = "Gemensamt hushåll",
            Members = [new HouseholdMember { Name = "Medlem", UserId = _testUserId, IsActive = true }]
        };
        var account = new BankSource { Name = "Gemensamt konto", UserId = _testUserId };
        _context.Households.Add(household);
        _context.BankSources.Add(account);
        _context.Transactions.AddRange(
            new Transaction { BankSource = account, UserId = _testUserId, Description = "Befintlig transaktion" },
            new Transaction { BankSource = account, UserId = _testUserId, Description = "En till transaktion" });
        await _context.SaveChangesAsync();

        var currentUser = Mock.Of<ICurrentUserService>(service =>
            service.IsAuthenticated && service.UserId == _testUserId);
        var service = new BankSourceService(_context, currentUser);
        account.HouseholdId = household.HouseholdId;

        await service.UpdateBankSourceAsync(account);

        Assert.AreEqual(household.HouseholdId, account.HouseholdId);
        Assert.AreEqual(2, await _context.Transactions.CountAsync(transaction =>
            transaction.HouseholdId == household.HouseholdId));
    }

    [TestMethod]
    public async Task UpdateBankSourceAsyncRejectsHouseholdWithoutActiveMembership()
    {
        var household = new Household
        {
            Name = "Annat hushåll",
            Members = [new HouseholdMember { Name = "Annan", UserId = "other-user", IsActive = true }]
        };
        var account = new BankSource { Name = "Personligt konto", UserId = _testUserId };
        _context.Households.Add(household);
        _context.BankSources.Add(account);
        await _context.SaveChangesAsync();

        var currentUser = Mock.Of<ICurrentUserService>(service =>
            service.IsAuthenticated && service.UserId == _testUserId);
        var service = new BankSourceService(_context, currentUser);
        account.HouseholdId = household.HouseholdId;

        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => service.UpdateBankSourceAsync(account));
        await _context.Entry(account).ReloadAsync();
        Assert.IsNull(account.HouseholdId);
    }

    [TestMethod]
    public async Task OnlyActiveMembersSeeSelectedAccountsAndCannotEditThem()
    {
        var partner = new HouseholdMember { Name = "Partner", UserId = "partner", IsActive = true };
        var household = new Household
        {
            Name = "Hushåll",
            Members = [new HouseholdMember { Name = "Ägare", UserId = _testUserId, IsActive = true }, partner]
        };
        var shared = new BankSource
        {
            Name = "Delat 1234-987654", ClearingNumber = "1234", AccountNumber = "987654",
            UserId = _testUserId, Household = household, InitialBalance = 200m
        };
        var privateAccount = new BankSource { Name = "Privat", UserId = _testUserId };
        _context.BankSources.AddRange(shared, privateAccount);
        _context.Transactions.AddRange(
            new Transaction { BankSource = shared, UserId = _testUserId, Amount = 30m },
            new Transaction { BankSource = shared, UserId = "outsider", Amount = 90m });
        await _context.SaveChangesAsync();
        var partnerService = new BankSourceService(_context, Mock.Of<ICurrentUserService>(user =>
            user.IsAuthenticated && user.UserId == "partner"));
        var outsiderService = new BankSourceService(_context, Mock.Of<ICurrentUserService>(user =>
            user.IsAuthenticated && user.UserId == "outsider"));

        var summary = (await partnerService.GetSharedAccountsAsync()).Single();
        Assert.AreEqual("Delat ••••-••••", summary.Name);
        Assert.AreEqual(170m, summary.Balance);
        Assert.IsEmpty(await outsiderService.GetSharedAccountsAsync());
        Assert.IsNull(await partnerService.GetBankSourceByIdAsync(shared.BankSourceId));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            partnerService.UpdateBankSourceAsync(new BankSource { BankSourceId = shared.BankSourceId, Name = "Ändrat" }));
        await partnerService.DeleteBankSourceAsync(shared.BankSourceId);
        Assert.IsTrue(await _context.BankSources.AnyAsync(account => account.BankSourceId == shared.BankSourceId));

        var ownerService = new BankSourceService(_context, Mock.Of<ICurrentUserService>(user =>
            user.IsAuthenticated && user.UserId == _testUserId));
        await ownerService.UpdateBankSourceAsync(new BankSource { BankSourceId = shared.BankSourceId, Name = "Delat" });
        Assert.IsEmpty(await partnerService.GetSharedAccountsAsync());

        await ownerService.UpdateBankSourceAsync(new BankSource
        {
            BankSourceId = shared.BankSourceId, Name = "Delat", HouseholdId = household.HouseholdId
        });
        partner.IsActive = false;
        await _context.SaveChangesAsync();
        Assert.IsEmpty(await partnerService.GetSharedAccountsAsync());
    }

    [TestMethod]
    public async Task StaleAccountEditCannotOverwriteNewerHouseholdLink()
    {
        var options = new DbContextOptionsBuilder<PrivatekonomyContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var first = new PrivatekonomyContext(options);
        await using var second = new PrivatekonomyContext(options);
        var household = new Household
        {
            Name = "Nytt hushåll",
            Members = [new HouseholdMember { Name = "Ägare", UserId = _testUserId, IsActive = true }]
        };
        var account = new BankSource { Name = "Konto", UserId = _testUserId };
        first.AddRange(household, account);
        await first.SaveChangesAsync();
        var user = Mock.Of<ICurrentUserService>(service => service.IsAuthenticated && service.UserId == _testUserId);

        await new BankSourceService(second, user).UpdateBankSourceAsync(new BankSource
        {
            BankSourceId = account.BankSourceId, Name = account.Name, HouseholdId = household.HouseholdId
        });

        await Assert.ThrowsExactlyAsync<DbUpdateConcurrencyException>(() =>
            new BankSourceService(first, user).UpdateBankSourceAsync(new BankSource
            {
                BankSourceId = account.BankSourceId, Name = account.Name
            }));
        Assert.AreEqual(household.HouseholdId, (await second.BankSources.AsNoTracking().SingleAsync()).HouseholdId);
    }

    [TestMethod]
    public void HouseholdAccountMigrationIsDiscoverable()
    {
        var options = new DbContextOptionsBuilder<PrivatekonomyContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using var context = new PrivatekonomyContext(options);

        Assert.IsTrue(context.Database.GetMigrations()
            .Contains("20261122173352_AddHouseholdToBankSource"));
    }

    [TestMethod]
    public async Task DeleteBankSourceAsyncRemovesAccount()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "To Be Deleted",
            AccountType = "checking",
            Currency = "SEK",
            UserId = _testUserId
        };

        var created = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Act
        await _bankSourceService.DeleteBankSourceAsync(created.BankSourceId);

        // Assert
        var deleted = await _bankSourceService.GetBankSourceByIdAsync(created.BankSourceId);
        Assert.IsNull(deleted);
    }

    [TestMethod]
    public async Task CreateBankSourceAsyncWithOpenedDateStoresCorrectly()
    {
        // Arrange
        var openedDate = new DateTime(2023, 1, 15);
        var bankSource = new BankSource
        {
            Name = "New Account",
            AccountType = "savings",
            Currency = "SEK",
            OpenedDate = openedDate,
            InitialBalance = 10000,
            UserId = _testUserId
        };

        // Act
        var result = await _bankSourceService.CreateBankSourceAsync(bankSource);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual(openedDate, result.OpenedDate);
        Assert.AreEqual(10000, result.InitialBalance);
    }

    [TestMethod]
    public async Task UpdateBankSourceAsyncCanCloseAccount()
    {
        // Arrange
        var bankSource = new BankSource
        {
            Name = "Active Account",
            AccountType = "checking",
            Currency = "SEK",
            UserId = _testUserId
        };

        var created = await _bankSourceService.CreateBankSourceAsync(bankSource);
        
        // Close the account
        created.ClosedDate = DateTime.UtcNow;

        // Act
        var result = await _bankSourceService.UpdateBankSourceAsync(created);

        // Assert
        Assert.IsNotNull(result);
        Assert.IsNotNull(result.ClosedDate);
        Assert.IsTrue(result.ClosedDate <= DateTime.UtcNow);
    }
}
