using Microsoft.EntityFrameworkCore;

using Moq;

using Privatekonomi.Core.Data;
using Privatekonomi.Core.Models;
using Privatekonomi.Core.Services;

namespace Privatekonomi.Core.Tests;

[TestClass]
public class TransactionServiceTests : IDisposable
{
    private readonly PrivatekonomyContext _context;
    private readonly TestDbContextFactory _contextFactory;
    private readonly Mock<IAuditLogService> _mockAuditLogService;
    private readonly Mock<ICategoryRuleService> _mockCategoryRuleService;
    private readonly TransactionService _transactionService;
    private bool _disposed;

    public TransactionServiceTests()
    {
        var options = new DbContextOptionsBuilder<PrivatekonomyContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        _context = new PrivatekonomyContext(options);
        _contextFactory = new TestDbContextFactory(options);
        _mockAuditLogService = new Mock<IAuditLogService>();
        _mockCategoryRuleService = new Mock<ICategoryRuleService>();

        _transactionService = new TransactionService(
            _contextFactory,
            _mockCategoryRuleService.Object,
            _mockAuditLogService.Object,
            null);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _context?.Database.EnsureDeleted();
        _context?.Dispose();
        _disposed = true;
        GC.SuppressFinalize(this);
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncValidUpdateSuccessfullyUpdatesTransaction()
    {
        // Arrange
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = DateTime.UtcNow.Date,
            Description = "Original Description",
            Payee = "Original Payee",
            Notes = "Original Notes",
            Tags = "tag1,tag2",
            IsLocked = false,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            UpdatedAt = DateTime.UtcNow.AddHours(-1)
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        // Act
        var result = await _transactionService.UpdateTransactionWithAuditAsync(
            transaction.TransactionId,
            200m,
            DateTime.UtcNow.Date.AddDays(1),
            "Updated Description",
            "Updated Payee",
            "Updated Notes",
            "tag3,tag4",
            null,
            transaction.UpdatedAt,
            "testuser",
            "127.0.0.1");

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual(200m, result.Amount);
        Assert.AreEqual(DateTime.UtcNow.Date.AddDays(1), result.Date);
        Assert.AreEqual("Updated Description", result.Description);
        Assert.AreEqual("Updated Payee", result.Payee);
        Assert.AreEqual("Updated Notes", result.Notes);
        Assert.AreEqual("tag3,tag4", result.Tags);
        Assert.IsNotNull(result.UpdatedAt);

        // Verify audit log was called
        _mockAuditLogService.Verify(x => x.LogTransactionUpdateAsync(
            It.IsAny<Transaction>(),
            It.IsAny<Transaction>(),
            "testuser",
            "127.0.0.1"), Times.Once);
    }

    [TestMethod]
    public async Task UpdateTransactionAsyncImportedAmountRequiresExplicitUnlockAndPreservesAccountIdentity()
    {
        var importedTransaction = new Transaction
        {
            Amount = 100m,
            Date = new DateTime(2024, 3, 1),
            Description = "Imported transaction",
            AccountNumber = "1234567891",
            ClearingNumber = "84525",
            Imported = true,
            ImportSource = "Swedbank CSV (manuell)",
            UserId = "testuser",
            CreatedAt = DateTime.UtcNow,
            ValidFrom = DateTime.UtcNow
        };
        _context.Transactions.Add(importedTransaction);
        await _context.SaveChangesAsync();
        var update = new Transaction
        {
            TransactionId = importedTransaction.TransactionId,
            Amount = 125m,
            Date = importedTransaction.Date,
            Description = "Corrected description"
        };

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _transactionService.UpdateTransactionAsync(update));

        var updatedTransaction = await _transactionService.UpdateTransactionAsync(
            update,
            allowImportedAmountChange: true);

        Assert.AreEqual(125m, updatedTransaction.Amount);
        Assert.IsTrue(updatedTransaction.Imported);
        Assert.AreEqual("Swedbank CSV (manuell)", updatedTransaction.ImportSource);
        Assert.AreEqual("1234567891", updatedTransaction.AccountNumber);
        Assert.AreEqual("84525", updatedTransaction.ClearingNumber);
        Assert.AreEqual("testuser", updatedTransaction.UserId);
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncImportedAmountRequiresExplicitUnlock()
    {
        var importedTransaction = new Transaction
        {
            Amount = 100m,
            Date = new DateTime(2024, 3, 1),
            Description = "Imported transaction",
            Imported = true,
            CreatedAt = DateTime.UtcNow,
            ValidFrom = DateTime.UtcNow
        };
        _context.Transactions.Add(importedTransaction);
        await _context.SaveChangesAsync();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _transactionService.UpdateTransactionWithAuditAsync(
            importedTransaction.TransactionId,
            125m,
            importedTransaction.Date,
            importedTransaction.Description,
            null,
            null,
            null,
            null,
            null,
            "testuser",
            "127.0.0.1"));

        var updatedTransaction = await _transactionService.UpdateTransactionWithAuditAsync(
            importedTransaction.TransactionId,
            125m,
            importedTransaction.Date,
            importedTransaction.Description,
            null,
            null,
            null,
            null,
            null,
            "testuser",
            "127.0.0.1",
            allowImportedAmountChange: true);

        Assert.AreEqual(125m, updatedTransaction.Amount);
    }

    [TestMethod]
    public async Task CreateTransactionAsyncNormalizesTimeComponentToMidnight()
    {
        // Arrange
        var transactionDate = new DateTime(2026, 8, 28, 14, 30, 45, DateTimeKind.Utc);
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = transactionDate,
            Description = "Time should be stripped",
            UserId = "another-user"
        };

        // Act
        var createdTransaction = await ForUser("owner").CreateTransactionAsync(transaction);

        // Assert
        Assert.AreEqual(transactionDate.Date, createdTransaction.Date);
        Assert.AreEqual(TimeSpan.Zero, createdTransaction.Date.TimeOfDay);
        Assert.AreEqual("owner", (await _context.Transactions.SingleAsync()).UserId);
    }

    [TestMethod]
    public async Task CreateTransactionAsyncInheritsHouseholdFromLinkedAccount()
    {
        var household = new Household
        {
            Name = "Gemensamt hushåll",
            Members = [new HouseholdMember { Name = "Ägare", UserId = "owner", IsActive = true }]
        };
        var account = new BankSource { Name = "Gemensamt konto", Household = household, UserId = "owner" };
        _context.Households.Add(household);
        _context.BankSources.Add(account);
        await _context.SaveChangesAsync();

        var transaction = new Transaction
        {
            BankSourceId = account.BankSourceId,
            Amount = 75m,
            Date = new DateTime(2026, 11, 22),
            Description = "Ny kontotransaktion"
        };

        var created = await ForUser("owner").CreateTransactionAsync(transaction);

        Assert.AreEqual(household.HouseholdId, created.HouseholdId);

        household.Members.Single().IsActive = false;
        await _context.SaveChangesAsync();
        var next = await ForUser("owner").CreateTransactionAsync(new Transaction
        {
            BankSourceId = account.BankSourceId, Amount = 50m, Description = "Personlig transaktion"
        });
        Assert.IsNull(next.HouseholdId);
        Assert.AreEqual("owner", next.UserId);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => ForUser("owner").CreateTransactionAsync(
            new Transaction { BankSourceId = account.BankSourceId, HouseholdId = household.HouseholdId }));
    }

    [TestMethod]
    public async Task AnonymousAndOtherUsersCannotReadOrChangeTransactions()
    {
        var account = new BankSource { Name = "Bobs konto", UserId = "bob" };
        var transaction = new Transaction { BankSource = account, UserId = "bob", Amount = 100m, Description = "Bobs köp" };
        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();
        var anonymous = ForUser(null);
        var alice = ForUser("alice");
        Assert.IsFalse((await anonymous.GetAllTransactionsAsync()).Any());
        Assert.IsNull(await alice.GetTransactionByIdAsync(transaction.TransactionId));
        Assert.IsNotNull(await ForUser("bob").GetTransactionByIdAsync(transaction.TransactionId));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => anonymous.CreateTransactionAsync(new Transaction()));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
            alice.CreateTransactionAsync(new Transaction { BankSourceId = account.BankSourceId }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            alice.UpdateTransactionAsync(new Transaction { TransactionId = transaction.TransactionId, Amount = 99m }));
        await alice.DeleteTransactionAsync(transaction.TransactionId);
        Assert.AreEqual(100m, (await _context.Transactions.AsNoTracking().SingleAsync()).Amount);
    }

    private TransactionService ForUser(string? userId) => new(_contextFactory, _mockCategoryRuleService.Object,
        _mockAuditLogService.Object, Mock.Of<ICurrentUserService>(service =>
            service.IsAuthenticated == (userId != null) && service.UserId == userId));

    [TestMethod]
    public async Task UpdateTransactionCategoriesAsyncStoresAndClearsTotalsExclusion()
    {
        // Arrange
        var transaction = new Transaction
        {
            Date = DateTime.Today,
            Amount = 250m,
            Description = "Uncategorized transaction"
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        // Act
        await _transactionService.UpdateTransactionCategoriesAsync(
            transaction.TransactionId,
            new List<TransactionCategory>(),
            isExcludedFromTotals: true);

        // Assert
        await using (var verificationContext = _contextFactory.CreateDbContext())
        {
            Assert.IsTrue((await verificationContext.Transactions.SingleAsync()).IsExcludedFromTotals);
        }

        // Act
        await _transactionService.UpdateTransactionCategoriesAsync(
            transaction.TransactionId,
            new List<TransactionCategory>());

        // Assert
        await using (var verificationContext = _contextFactory.CreateDbContext())
        {
            Assert.IsFalse((await verificationContext.Transactions.SingleAsync()).IsExcludedFromTotals);
        }
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncAmountZeroThrowsArgumentException()
    {
        // Arrange
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = DateTime.UtcNow.Date,
            Description = "Test",
            IsLocked = false,
            CreatedAt = DateTime.UtcNow
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        // Act & Assert
        try
        {
            await _transactionService.UpdateTransactionWithAuditAsync(
                transaction.TransactionId,
                0m, // Invalid amount
                DateTime.UtcNow.Date,
                "Description",
                null,
                null,
                null,
                null,
                null,
                null,
                null);
            Assert.Fail("Expected ArgumentException was not thrown");
        }
        catch (ArgumentException)
        {
            // Expected exception
        }
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncNegativeAmountThrowsArgumentException()
    {
        // Arrange
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = DateTime.UtcNow.Date,
            Description = "Test",
            IsLocked = false,
            CreatedAt = DateTime.UtcNow
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        // Act & Assert
        try
        {
            await _transactionService.UpdateTransactionWithAuditAsync(
                transaction.TransactionId,
                -50m, // Invalid amount
                DateTime.UtcNow.Date,
                "Description",
                null,
                null,
                null,
                null,
                null,
                null,
                null);
            Assert.Fail("Expected ArgumentException was not thrown");
        }
        catch (ArgumentException)
        {
            // Expected exception
        }
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncEmptyDescriptionThrowsArgumentException()
    {
        // Arrange
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = DateTime.UtcNow.Date,
            Description = "Test",
            IsLocked = false,
            CreatedAt = DateTime.UtcNow
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        // Act & Assert
        try
        {
            await _transactionService.UpdateTransactionWithAuditAsync(
                transaction.TransactionId,
                100m,
                DateTime.UtcNow.Date,
                "", // Invalid description
                null,
                null,
                null,
                null,
                null,
                null,
                null);
            Assert.Fail("Expected ArgumentException was not thrown");
        }
        catch (ArgumentException)
        {
            // Expected exception
        }
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncLockedTransactionThrowsInvalidOperationException()
    {
        // Arrange
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = DateTime.UtcNow.Date,
            Description = "Test",
            IsLocked = true, // Transaction is locked
            CreatedAt = DateTime.UtcNow
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        // Act & Assert
        InvalidOperationException? exception = null;
        try
        {
            await _transactionService.UpdateTransactionWithAuditAsync(
                transaction.TransactionId,
                100m,
                DateTime.UtcNow.Date,
                "Description",
                null,
                null,
                null,
                null,
                null,
                null,
                null);
            Assert.Fail("Expected InvalidOperationException was not thrown");
        }
        catch (InvalidOperationException ex)
        {
            exception = ex;
        }

        Assert.IsNotNull(exception);
        StringAssert.Contains(exception.Message, "locked");
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncConcurrentModificationThrowsInvalidOperationException()
    {
        // Arrange
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = DateTime.UtcNow.Date,
            Description = "Test",
            IsLocked = false,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            UpdatedAt = DateTime.UtcNow // Current timestamp
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        // Act & Assert
        InvalidOperationException? exception = null;
        try
        {
            await _transactionService.UpdateTransactionWithAuditAsync(
                transaction.TransactionId,
                100m,
                DateTime.UtcNow.Date,
                "Description",
                null,
                null,
                null,
                null,
                DateTime.UtcNow.AddMinutes(-5), // Old timestamp indicating concurrent modification
                null,
                null);
            Assert.Fail("Expected InvalidOperationException was not thrown");
        }
        catch (InvalidOperationException ex)
        {
            exception = ex;
        }

        Assert.IsNotNull(exception);
        StringAssert.Contains(exception.Message, "modified by another user");
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncTransactionNotFoundThrowsInvalidOperationException()
    {
        // Act & Assert
        InvalidOperationException? exception = null;
        try
        {
            await _transactionService.UpdateTransactionWithAuditAsync(
                999, // Non-existent ID
                100m,
                DateTime.UtcNow.Date,
                "Description",
                null,
                null,
                null,
                null,
                null,
                null,
                null);
            Assert.Fail("Expected InvalidOperationException was not thrown");
        }
        catch (InvalidOperationException ex)
        {
            exception = ex;
        }

        Assert.IsNotNull(exception);
        StringAssert.Contains(exception.Message, "not found");
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncWithCategoriesUpdatesCategoriesCorrectly()
    {
        // Arrange
        var category1 = new Category { CategoryId = 1, Name = "Category1" };
        var category2 = new Category { CategoryId = 2, Name = "Category2" };
        _context.Categories.AddRange(category1, category2);

        var transaction = new Transaction
        {
            Amount = 100m,
            Date = DateTime.UtcNow.Date,
            Description = "Test",
            IsLocked = false,
            CreatedAt = DateTime.UtcNow
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        var categories = new List<(int CategoryId, decimal Amount)>
        {
            (1, 60m),
            (2, 40m)
        };

        // Act
        var result = await _transactionService.UpdateTransactionWithAuditAsync(
            transaction.TransactionId,
            100m,
            DateTime.UtcNow.Date,
            "Description",
            null,
            null,
            null,
            categories,
            null,
            null,
            null);

        // Assert
        await using var verifyContext = _contextFactory.CreateDbContext();
        var updatedTransaction = await verifyContext.Transactions
            .Include(t => t.TransactionCategories)
            .FirstOrDefaultAsync(t => t.TransactionId == transaction.TransactionId);

        Assert.IsNotNull(updatedTransaction);
        Assert.AreEqual(2, updatedTransaction.TransactionCategories.Count);
        Assert.IsTrue(updatedTransaction.TransactionCategories.Any(tc => tc.CategoryId == 1 && tc.Amount == 60m));
        Assert.IsTrue(updatedTransaction.TransactionCategories.Any(tc => tc.CategoryId == 2 && tc.Amount == 40m));
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncWithNullUpdatedAtAllowsUpdate()
    {
        // Arrange
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = DateTime.UtcNow.Date,
            Description = "Test",
            IsLocked = false,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        // Act - No exception should be thrown when clientUpdatedAt is null
        var result = await _transactionService.UpdateTransactionWithAuditAsync(
            transaction.TransactionId,
            150m,
            DateTime.UtcNow.Date,
            "Updated Description",
            null,
            null,
            null,
            null,
            null, // No timestamp for optimistic locking
            null,
            null);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual(150m, result.Amount);
    }

    [TestMethod]
    public async Task UpdateTransactionWithAuditAsyncNormalizesTimeComponentToMidnight()
    {
        // Arrange
        var transaction = new Transaction
        {
            Amount = 100m,
            Date = new DateTime(2026, 8, 27, 8, 15, 0, DateTimeKind.Utc),
            Description = "Test",
            IsLocked = false,
            CreatedAt = DateTime.UtcNow
        };

        _context.Transactions.Add(transaction);
        await _context.SaveChangesAsync();

        var updatedDate = new DateTime(2026, 8, 28, 22, 45, 0, DateTimeKind.Utc);

        // Act
        var result = await _transactionService.UpdateTransactionWithAuditAsync(
            transaction.TransactionId,
            150m,
            updatedDate,
            "Updated Description",
            null,
            null,
            null,
            null,
            null,
            null,
            null);

        // Assert
        Assert.AreEqual(updatedDate.Date, result.Date);
        Assert.AreEqual(TimeSpan.Zero, result.Date.TimeOfDay);
    }
}
