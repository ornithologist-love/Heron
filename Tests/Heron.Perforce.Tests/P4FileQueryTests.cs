using FluentAssertions;
using Xunit;

namespace Heron.Perforce.Tests;

[Anchor("Docs/perforce.md#live-client-files")]
public sealed class P4FileQueryTests
{
    [Fact]
    public void Connection_reset_is_retryable_unless_a_permission_error_is_present()
    {
        const string reset = "read: socket: WSAECONNRESET";
        P4Failure.Classify(1, "", reset).Should().Be(P4FailureKind.ConnectionFailed);
        P4Failure.Classify(1, "", "TCP receive failed.").Should().Be(P4FailureKind.ConnectionFailed);
        P4Failure.Classify(1, "", reset + "\nNo permission for this operation").Should().Be(P4FailureKind.PermissionDenied);
    }

    [Fact]
    public void Mixed_visibility_preserves_matches_but_a_failed_query_never_returns_partial_results()
    {
        const string missing = "//sample/absent - no such file(s).\n//sample/hidden - file(s) not in client view.";
        const string found = "//sample/visible";
        static P4Query<IReadOnlyList<string>> Complete(string detail) =>
            P4NetTransport.CompleteLiveFileQuery(P4NetRun.Fail(P4FailureKind.Unknown, detail, []), [found]);

        var result = Complete(missing);
        result.Success.Should().BeTrue();
        result.Value.Should().Equal(found);
        Complete(missing + "\nConnection closed.").Success.Should().BeFalse();
        Complete("").Success.Should().BeFalse();
    }
}
