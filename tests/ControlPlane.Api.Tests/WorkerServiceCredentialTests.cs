using System.Security.Cryptography;

namespace ControlPlane.Api.Tests;

public class WorkerServiceCredentialTests
{
    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void Authenticate_AcceptsCurrentAndPreviousTokensDuringRotation()
    {
        var current = NewToken();
        var previous = NewToken();
        var credential = WorkerServiceCredential.Create(current, previous);

        Assert.NotNull(credential);
        Assert.True(credential.Authenticate(string.Concat("Bearer", " ", current)));
        Assert.True(credential.Authenticate(string.Concat("Bearer", " ", previous)));
        Assert.False(credential.Authenticate(string.Concat("Bearer", " ", NewToken())));
        Assert.False(credential.Authenticate($"bearer {previous}"));
        Assert.False(credential.Authenticate(string.Concat("Bearer", " ", previous, " ")));
        Assert.False(credential.Authenticate(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Authenticate_RejectsPreviousTokenAfterRetirement(string? retired)
    {
        var current = NewToken();
        var previous = NewToken();
        var credential = WorkerServiceCredential.Create(current, retired);

        Assert.NotNull(credential);
        Assert.True(credential.Authenticate(string.Concat("Bearer", " ", current)));
        Assert.False(credential.Authenticate(string.Concat("Bearer", " ", previous)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("too-short")]
    public void Create_PreviousTokenCannotReplaceMissingOrMalformedCurrentToken(string? current) =>
        Assert.Null(WorkerServiceCredential.Create(current, NewToken()));

    [Theory]
    [InlineData("   ")]
    [InlineData("too-short")]
    [InlineData("not base64 not base64 not base64 not base64!=")]
    public void Create_FailsClosedForMalformedPreviousToken(string previous) =>
        Assert.Null(WorkerServiceCredential.Create(NewToken(), previous));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("too-short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("not base64 not base64 not base64 not base64!=")]
    public void Create_FailsClosedForUnsetOrMalformedValues(string? value) =>
        Assert.Null(WorkerServiceCredential.Create(value));

    [Fact]
    public void Authenticate_AcceptsOnlyTheExactBearerToken()
    {
        var token = NewToken();
        var credential = WorkerServiceCredential.Create(token);
        Assert.NotNull(credential);
        Assert.True(credential.Authenticate($"Bearer {token}"));
        Assert.False(credential.Authenticate(null));
        Assert.False(credential.Authenticate(""));
        Assert.False(credential.Authenticate(token));
        Assert.False(credential.Authenticate($"bearer {token}"));
        Assert.False(credential.Authenticate($"Basic {token}"));
        Assert.False(credential.Authenticate($"Bearer {NewToken()}"));
        var changedToken = (token[0] == 'A' ? 'B' : 'A') + token[1..];
        Assert.False(credential.Authenticate(string.Concat("Bearer", " ", changedToken)));
        Assert.False(credential.Authenticate($"Bearer {token} "));
        Assert.False(credential.Authenticate("Bearer "));
    }

    [Fact]
    public void Authenticate_RejectsOperatorBootstrapAndSessionTokens()
    {
        var workerToken = NewToken();
        var bootstrap = NewToken();
        var credential = WorkerServiceCredential.Create(workerToken);
        var sessions = LocalOperatorSessions.Create(bootstrap, Guid.NewGuid().ToString());
        Assert.NotNull(credential);
        Assert.NotNull(sessions);
        var session = sessions.IssueSessionToken(bootstrap);
        Assert.NotNull(session);

        Assert.False(credential.Authenticate($"Bearer {bootstrap}"));
        Assert.False(credential.Authenticate($"Bearer {session}"));
        // And the reverse: the service credential is not an operator session.
        Assert.Null(sessions.Authenticate($"Bearer {workerToken}"));
    }
}
