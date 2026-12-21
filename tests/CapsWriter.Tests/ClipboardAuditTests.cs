using CapsWriter.Platform.Output;

namespace CapsWriter.Tests;

public sealed class ClipboardAuditTests
{
    [Theory]
    [InlineData(null, "Clipboard operation: restore-snapshot, before=10, after=11")]
    [InlineData(0, "Clipboard operation: restore-snapshot, before=10, after=11, chars=0")]
    [InlineData(42, "Clipboard operation: restore-snapshot, before=10, after=11, chars=42")]
    public void AuditContainsOnlyOperationMetadata(int? count, string expected)
    {
        var lines = new List<string>();
        ClipboardAudit.Write(lines.Add, "restore-snapshot", 10, 11, count);
        Assert.Equal(expected, Assert.Single(lines));
    }

    [Fact]
    public void ADisabledAuditDoesNothing() => ClipboardAudit.Write(null, "copy-result", 1, 2, 10);

    [Fact]
    public void AFailingDiagnosticSinkCannotFailClipboardDelivery() =>
        ClipboardAudit.Write(_ => throw new IOException("log is full"), "paste-staging", 1, 2, 10);
}
