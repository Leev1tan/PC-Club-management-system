using Cms.Server.Billing;
using Cms.Server.Data;
using Cms.Server.Pos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Cms.Server.Tests;

/// <summary>
/// Review phase 23, finding 6: only the unique index of RefundOfSaleId means "already refunded" (a second refund at the same
/// moment). Another database error of the refund is not hidden behind that answer (SQLite and PostgreSQL).
/// </summary>
public abstract class RefundErrorTestsBase : IDisposable
{
    private readonly Lazy<IParallelDb> _lazy;

    protected RefundErrorTestsBase(Func<IParallelDb> create) => _lazy = new Lazy<IParallelDb>(create);

    private IParallelDb Db => _lazy.Value;

    public void Dispose()
    {
        if (_lazy.IsValueCreated) _lazy.Value.Dispose();
    }

    /// <summary>Changes the refund receipt (or the database) just before the refund receipt is saved.</summary>
    private sealed class BeforeRefund(Action<DbContext, SaleEntity> change) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var refunds = eventData.Context!.ChangeTracker.Entries<SaleEntity>()
                .Where(e => e.State == EntityState.Added && e.Entity.Kind == SaleKinds.Refund).Select(e => e.Entity).ToList();
            foreach (var refund in refunds) change(eventData.Context, refund);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private async Task<long> SaleAsync()
    {
        await using var db = Db.NewContext();
        var product = new ProductEntity { Id = Guid.NewGuid(), Name = "Кава", Category = "Кава", Price = 50m };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        var sale = await new SaleService(db).SellAsync(new[] { new SaleLine(product.Id, 1) }, PaymentMethods.Cash, null);
        Assert.True(sale.Ok, sale.Error?.Message);
        return sale.Value!.Id;
    }

    protected async Task Another_database_error_is_not_reported_as_an_earlier_refund()
    {
        var sale = await SaleAsync();
        // A player that does not exist: the foreign key refuses the row (not the unique index)
        await using (var db = Db.NewContext(new BeforeRefund((_, refund) => refund.UserId = Guid.NewGuid())))
            await Assert.ThrowsAsync<DbUpdateException>(() => new SaleService(db) { CanRefund = true, IsOwner = true }.RefundAsync(sale, "помилка бази"));
        await using (var db = Db.NewContext())
            Assert.False(await db.Sales.AnyAsync(s => s.RefundOfSaleId == sale)); // rolled back
    }

    protected async Task A_refund_at_the_same_moment_is_reported_as_an_earlier_refund()
    {
        var sale = await SaleAsync();
        // Another manager refunds the receipt after this refund checked it, just before this one is saved
        var done = false;
        await using var db = Db.NewContext(new BeforeRefund((context, refund) =>
        {
            if (done) return;
            done = true;
            context.Database.ExecuteSql(
                $"INSERT INTO \"Sales\" (\"CreatedUtc\", \"Kind\", \"RefundOfSaleId\", \"Method\", \"Total\") VALUES ({DateTimeOffset.UtcNow}, 'refund', {refund.RefundOfSaleId}, 'cash', {refund.Total})");
        }));
        var result = await new SaleService(db) { CanRefund = true, IsOwner = true }.RefundAsync(sale, "двічі одночасно");
        Assert.Equal("sale_already_refunded", result.Error?.Code);
    }
}

public sealed class SqliteRefundErrorTests : RefundErrorTestsBase
{
    public SqliteRefundErrorTests() : base(() => new SqliteFileDb()) { }

    [Fact] public Task Another_error() => Another_database_error_is_not_reported_as_an_earlier_refund();
    [Fact] public Task Same_moment() => A_refund_at_the_same_moment_is_reported_as_an_earlier_refund();
}

public sealed class PostgresRefundErrorTests : RefundErrorTestsBase
{
    public PostgresRefundErrorTests() : base(() => new PostgresDb()) { }

    [PostgresFact] public Task Another_error() => Another_database_error_is_not_reported_as_an_earlier_refund();
    [PostgresFact] public Task Same_moment() => A_refund_at_the_same_moment_is_reported_as_an_earlier_refund();
}
