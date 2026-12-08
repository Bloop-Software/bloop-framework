using System.Text;
using Xunit;

namespace Bloop.Tests;

public class SensitiveMembersTests
{
    private sealed record Login(string Email, [property: Sensitive] string Password, int Attempts)
    {
        private bool PrintMembers(StringBuilder builder) => SensitiveMembers.Print(this, builder);
    }

    private record Credential(string Name, [Sensitive] string? Secret)
    {
        protected virtual bool PrintMembers(StringBuilder builder) => SensitiveMembers.Print(this, builder);
    }

    private sealed record RotatedCredential(string Name, string? Secret, int Version) : Credential(Name, Secret);

    private sealed record Unmarked(string Name, string Password);

    [Fact]
    public void Print_MasksMarkedMembers_AndPrintsTheRestAsARecordWould()
    {
        Assert.Equal(
            "Login { Email = person@example.com, Password = ***, Attempts = 3 }",
            new Login("person@example.com", "hunter2", 3).ToString());
    }

    [Fact]
    public void Print_ParameterMarkedWithoutAPropertyTarget_IsMaskedToo()
    {
        Assert.Equal("Credential { Name = api, Secret = *** }", new Credential("api", "s3cret").ToString());
    }

    [Fact]
    public void Print_DerivedRecord_KeepsTheBaseMasking_AndPrintsEachMemberOnce()
    {
        Assert.Equal(
            "RotatedCredential { Name = api, Secret = ***, Version = 2 }",
            new RotatedCredential("api", "s3cret", 2).ToString());
    }

    [Fact]
    public void IsSensitive_IsTrueOnlyForMarkedProperties()
    {
        Assert.True(SensitiveMembers.IsSensitive(typeof(Login).GetProperty(nameof(Login.Password))!));
        Assert.True(SensitiveMembers.IsSensitive(typeof(Credential).GetProperty(nameof(Credential.Secret))!));
        Assert.False(SensitiveMembers.IsSensitive(typeof(Login).GetProperty(nameof(Login.Email))!));
        Assert.False(SensitiveMembers.IsSensitive(typeof(Unmarked).GetProperty(nameof(Unmarked.Password))!));
    }
}
