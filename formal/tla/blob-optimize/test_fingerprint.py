import contextlib
import io
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import fingerprint
from fingerprint import member_body


class MemberBodyTests(unittest.TestCase):
    def test_hash_input_includes_every_overload(self):
        source = """
public async Task RecoverCompactionsAsync(CancellationToken token = default)
{
    await RecoverCompactionsAsync(ownership);
}
private async Task RecoverCompactionsAsync(BlobCompactionOwnership ownership)
{
    await ScanAsync(ownership);
}
"""
        before = member_body(source, "RecoverCompactionsAsync", "service.cs")
        after = member_body(
            source.replace("ScanAsync(ownership)", "ScanOtherAsync(ownership)"),
            "RecoverCompactionsAsync",
            "service.cs",
        )
        self.assertIn("CancellationToken token", before)
        self.assertIn("BlobCompactionOwnership ownership", before)
        self.assertNotEqual(before, after)

    def test_route_parameter_braces_do_not_end_member(self):
        source = """
    [HttpPut("{project}/{experiment}/optimize")]
    public async Task Optimize()
    {
        await RunAsync();
    }
    public void Other() { }
"""
        body = member_body(source, "Optimize", "controller.cs")
        self.assertIn("await RunAsync();", body)
        self.assertNotIn("Other", body)

    def test_removed_member_fails_closed(self):
        with self.assertRaisesRegex(SystemExit, "found 0"):
            member_body("public void Other() { }", "Optimize", "controller.cs")

    def test_gate_fails_when_a_covered_method_changes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "service.cs"
            source.write_text("public void Optimize() { Save(); }")
            with (
                patch.object(fingerprint, "ROOT", root),
                patch.object(fingerprint, "MODELLED", [("service.cs", "Optimize")]),
                patch.object(fingerprint, "FINGERPRINT", root / "code.fingerprint"),
                contextlib.redirect_stdout(io.StringIO()) as output,
            ):
                with patch("sys.argv", ["fingerprint.py", "--update"]):
                    self.assertEqual(0, fingerprint.main())
                source.write_text("public void Optimize() { Delete(); }")
                with patch("sys.argv", ["fingerprint.py", "--check"]):
                    self.assertEqual(1, fingerprint.main())
                self.assertIn("service.cs#Optimize", output.getvalue())
                self.assertIn("blob-compaction-tla/SKILL.md", output.getvalue())
