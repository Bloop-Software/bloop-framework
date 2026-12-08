using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using Xunit;

namespace Bloop.EntityFramework.Tests;

public class DbUpdateExceptionExtensionsTests
{
    private sealed class ProviderException(string sqlState) : DbException("provider error")
    {
        public override string SqlState => sqlState;
    }

    [Theory]
    [InlineData("23505", true)]
    [InlineData("23503", false)]
    public void AUniqueViolation_IsRecognisedByItsStandardCode(string sqlState, bool expected) =>
        Assert.Equal(expected, new DbUpdateException("failed", new ProviderException(sqlState)).IsUniqueViolation);

    [Fact]
    public void AFailureWithoutAProviderError_IsNotAUniqueViolation() =>
        Assert.False(new DbUpdateException("failed", new InvalidOperationException()).IsUniqueViolation);
}
