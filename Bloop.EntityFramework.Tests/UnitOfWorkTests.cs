using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Bloop.EntityFramework.Tests;

public class Note
{
    public int Id { get; set; }
    public string Text { get; set; } = "";
}

public class NotesContext(DbContextOptions options) : DbContext(options)
{
    public DbSet<Note> Notes => Set<Note>();
}

public class ReadOnlyNotesContext(DbContextOptions options) : NotesContext(options), IReadOnlyDbContext;

public class UnitOfWorkTests
{
    private static DbContextOptionsBuilder Options(string name) =>
        new DbContextOptionsBuilder()
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));

    private readonly string _first = Guid.NewGuid().ToString();
    private readonly string _second = Guid.NewGuid().ToString();

    [Fact]
    public async Task ExecuteAsync_SavesEveryContextAfterTheWork()
    {
        await using var first = new NotesContext(Options(_first).Options);
        await using var second = new NotesContext(Options(_second).Options);
        var unit = new UnitOfWork(first, second);

        var result = await unit.ExecuteAsync(() =>
        {
            first.Notes.Add(new Note { Text = "a" });
            second.Notes.Add(new Note { Text = "b" });
            return Task.FromResult(42);
        });

        Assert.Equal(42, result);
        Assert.False(unit.IsActive);
        await using var check = new NotesContext(Options(_second).Options);
        Assert.Equal("b", (await check.Notes.SingleAsync()).Text);
        Assert.Equal(EntityState.Unchanged, first.Entry(first.Notes.Local.Single()).State);
    }

    [Fact]
    public async Task ExecuteAsync_Nested_JoinsTheOuterUnit()
    {
        await using var context = new NotesContext(Options(_first).Options);
        var unit = new UnitOfWork(context);
        var activeInside = false;

        await unit.ExecuteAsync(async () =>
        {
            context.Notes.Add(new Note { Text = "outer" });
            await unit.ExecuteAsync(() =>
            {
                activeInside = unit.IsActive;
                context.Notes.Add(new Note { Text = "inner" });
                return Task.CompletedTask;
            });

            // The inner call must not have saved on its own.
            Assert.All(context.ChangeTracker.Entries(), e => Assert.Equal(EntityState.Added, e.State));
        });

        Assert.True(activeInside);
        Assert.Equal(2, await context.Notes.CountAsync());
    }

    [Fact]
    public async Task ExecuteAsync_Failure_DropsPendingChangesAndCanBeUsedAgain()
    {
        await using var context = new NotesContext(Options(_first).Options);
        var unit = new UnitOfWork(context);

        await Assert.ThrowsAsync<InvalidOperationException>(() => unit.ExecuteAsync(() =>
        {
            context.Notes.Add(new Note { Text = "doomed" });
            throw new InvalidOperationException("failed");
        }));

        Assert.False(unit.IsActive);
        Assert.Empty(context.ChangeTracker.Entries());

        await unit.ExecuteAsync(() =>
        {
            context.Notes.Add(new Note { Text = "kept" });
            return Task.CompletedTask;
        });

        Assert.Equal("kept", (await context.Notes.SingleAsync()).Text);
    }

    [Fact]
    public async Task AfterCommit_RunsOnceTheOutermostUnitHasSaved_InOrder()
    {
        await using var context = new NotesContext(Options(_first).Options);
        var unit = new UnitOfWork(context);
        var seen = new List<string>();

        await unit.ExecuteAsync(async () =>
        {
            context.Notes.Add(new Note { Text = "a" });
            unit.AfterCommit(async _ =>
            {
                await using var check = new NotesContext(Options(_first).Options);
                seen.Add($"saved {await check.Notes.CountAsync()}");
            });

            await unit.ExecuteAsync(() =>
            {
                unit.AfterCommit(_ =>
                {
                    seen.Add("inner");
                    return Task.CompletedTask;
                });
                return Task.CompletedTask;
            });

            Assert.Empty(seen);
        });

        Assert.Equal(["saved 1", "inner"], seen);

        await unit.ExecuteAsync(() => Task.CompletedTask);
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public async Task AfterCommit_DoesNotRun_WhenTheWorkFails()
    {
        await using var context = new NotesContext(Options(_first).Options);
        var unit = new UnitOfWork(context);
        var ran = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => unit.ExecuteAsync(() =>
        {
            unit.AfterCommit(_ =>
            {
                ran = true;
                return Task.CompletedTask;
            });
            throw new InvalidOperationException("failed");
        }));
        await unit.ExecuteAsync(() => Task.CompletedTask);

        Assert.False(ran);
    }

    [Fact]
    public async Task AfterCommit_OutsideAUnit_IsRefused()
    {
        await using var context = new NotesContext(Options(_first).Options);

        Assert.Throws<InvalidOperationException>(() => new UnitOfWork(context).AfterCommit(_ => Task.CompletedTask));
    }

    [Fact]
    public void Constructor_WithoutContexts_Throws()
    {
        Assert.Throws<ArgumentException>(() => new UnitOfWork());
    }

    [Fact]
    public async Task ReadOnlyContext_RefusesSaveChanges()
    {
        await using var context = new ReadOnlyNotesContext(Options(_first).AsReadOnly().Options);
        context.Notes.Add(new Note { Text = "x" });

        await Assert.ThrowsAsync<NotSupportedException>(() => context.SaveChangesAsync());
        Assert.Throws<NotSupportedException>(() => context.SaveChanges());
        Assert.Equal(QueryTrackingBehavior.NoTracking, context.ChangeTracker.QueryTrackingBehavior);
    }
}
