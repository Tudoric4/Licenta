using Licenta.Core.Security;

namespace Licenta.Tests.Security;

public sealed class BCryptPasswordHasherTests
{
    // The lowest allowed cost keeps the unit tests fast; the integration tests exercise cost 12.
    private const int Cost = 10;

    private readonly BCryptPasswordHasher _hasher = new();

    [Fact]
    public void Salt_is_2a_with_requested_cost_and_29_chars()
    {
        var salt = _hasher.GenerateSalt(12);

        Assert.Equal(29, salt.Length);
        Assert.StartsWith("$2a$12$", salt, StringComparison.Ordinal);
        Assert.Matches(@"^\$2a\$12\$[./A-Za-z0-9]{22}$", salt);
        Assert.NotEqual(salt, _hasher.GenerateSalt(12));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(9)]
    [InlineData(17)]
    [InlineData(31)]
    public void Salt_rejects_out_of_range_cost(int cost) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => _hasher.GenerateSalt(cost));

    [Fact]
    public async Task Proof_is_60_chars_and_starts_with_salt()
    {
        var salt = _hasher.GenerateSalt(Cost);

        var proof = await _hasher.ComputeProofAsync("correct horse battery", salt, CancellationToken.None);

        Assert.Equal(60, proof.Length);
        Assert.StartsWith(salt, proof, StringComparison.Ordinal);
        Assert.Matches(@"^\$2a\$10\$[./A-Za-z0-9]{53}$", proof);
    }

    [Fact]
    public async Task Proof_is_deterministic_for_same_salt_and_differs_for_other_salt()
    {
        var salt = _hasher.GenerateSalt(Cost);
        var otherSalt = _hasher.GenerateSalt(Cost);

        var first = await _hasher.ComputeProofAsync("correct horse battery", salt, CancellationToken.None);
        var second = await _hasher.ComputeProofAsync("correct horse battery", salt, CancellationToken.None);
        var other = await _hasher.ComputeProofAsync("correct horse battery", otherSalt, CancellationToken.None);
        var otherPassword = await _hasher.ComputeProofAsync("correct horse batterz", salt, CancellationToken.None);

        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
        Assert.NotEqual(first, otherPassword);
    }

    [Fact]
    public async Task Enhanced_mode_uses_bytes_after_the_72nd()
    {
        var salt = _hasher.GenerateSalt(Cost);
        var basePassword = new string('a', 100);
        var differsAtTheEnd = new string('a', 99) + "b";

        var first = await _hasher.ComputeProofAsync(basePassword, salt, CancellationToken.None);
        var second = await _hasher.ComputeProofAsync(differsAtTheEnd, salt, CancellationToken.None);

        Assert.NotEqual(first, second);

        // Plain BCrypt would truncate at 72 bytes and make these equal; this is what enhanced mode prevents.
        Assert.Equal(
            BCrypt.Net.BCrypt.HashPassword(basePassword, salt),
            BCrypt.Net.BCrypt.HashPassword(differsAtTheEnd, salt));
    }

    [Fact]
    public async Task Proof_runs_off_the_calling_thread()
    {
        // At cost 12 BCrypt takes far longer than returning from the call, so a task that is
        // still pending right after the call proves the work was not done on the caller's thread.
        var salt = _hasher.GenerateSalt(12);

        var task = _hasher.ComputeProofAsync("correct horse battery", salt, CancellationToken.None);
        Assert.False(task.IsCompleted);

        Assert.Equal(60, (await task).Length);
    }

    [Fact]
    public async Task Proof_does_not_start_when_already_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _hasher.ComputeProofAsync("correct horse battery", _hasher.GenerateSalt(Cost), cts.Token));
    }

    [Theory]
    [InlineData("$2a$31$abcdefghijklmnopqrstuv")] // would pin a CPU core for days
    [InlineData("$2a$17$abcdefghijklmnopqrstuv")]
    [InlineData("$2a$09$abcdefghijklmnopqrstuv")]
    [InlineData("$2a$04$abcdefghijklmnopqrstuv")]
    [InlineData("$2a$99$abcdefghijklmnopqrstuv")] // BCrypt itself would throw SaltParseException
    [InlineData("$2a$1x$abcdefghijklmnopqrstuv")]
    [InlineData("$2a$12$short")]
    [InlineData("")]
    public void Proof_refuses_out_of_range_or_malformed_salt_without_starting_work(string salt)
    {
        // Thrown synchronously by the call itself: no Task is created, so no BCrypt work starts.
        Assert.Throws<ArgumentException>(() => { _ = _hasher.ComputeProofAsync("correct horse battery", salt, CancellationToken.None); });
    }

    [Fact]
    public async Task Proof_accepts_non_ascii_passwords()
    {
        var salt = _hasher.GenerateSalt(Cost);

        var proof = await _hasher.ComputeProofAsync("parolă-ștearsă-💡", salt, CancellationToken.None);

        Assert.Equal(60, proof.Length);
    }
}
