using FluentAssertions;
using Xunit;

namespace Heron.Perforce.Tests;

[Anchor("Docs/perforce.md#live-client-files")]
public sealed class P4FileQueryTests
{

    [Fact]
    public void FileQueryRetainsVisibleMatchesOnlyWhenThereIsNoTransportOrPermissionFailure()
    {
        const string missing = "//sample/absent - no such file(s).\n//sample/hidden - file(s) not in client view.";
        const string found = "//sample/visible";
        static P4Query<IReadOnlyList<string>> Complete(string detail) =>
            P4NetTransport.CompleteLiveFileQuery(P4NetRun.Fail(P4FailureKind.Unknown, detail, []), [found]);

        var result = Complete(missing);
        result.Success.Should().BeTrue();
        result.Value.Should().Equal(found);
        const string reset = "read: socket: WSAECONNRESET";
        foreach (var (detail, expected) in new[]
        {
            (reset, P4FailureKind.ConnectionFailed),
            ("TCP receive failed.", P4FailureKind.ConnectionFailed),
            (reset + "\nNo permission for this operation", P4FailureKind.PermissionDenied)
        })
        {
            var kind = P4Failure.Classify(1, "", detail);
            kind.Should().Be(expected);
            P4NetTransport.CompleteLiveFileQuery(P4NetRun.Fail(kind, detail, []), [found]).Success.Should().BeFalse();
        }
        Complete(missing + "\nConnection closed.").Success.Should().BeFalse();
        Complete("").Success.Should().BeFalse();
    }
}
