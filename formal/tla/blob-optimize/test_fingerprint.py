import contextlib
import io
import shutil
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

    def test_gate_detects_changes_after_block_comments(self):
        for comment in ["/* } */", "/* { */", "/*\n } // {\n */"]:
            with self.subTest(comment=comment):
                with tempfile.TemporaryDirectory() as directory:
                    root = Path(directory)
                    source = root / "service.cs"
                    original = f"public int Optimize(int x) {{ {comment} return x; }}"
                    source.write_text(original)
                    with (
                        patch.object(fingerprint, "ROOT", root),
                        patch.object(fingerprint, "MODELLED", [("service.cs", "Optimize")]),
                        patch.object(fingerprint, "FINGERPRINT", root / "code.fingerprint"),
                        contextlib.redirect_stdout(io.StringIO()),
                    ):
                        with patch("sys.argv", ["fingerprint.py", "--update"]):
                            self.assertEqual(0, fingerprint.main())
                        source.write_text(original.replace("return x", "return -x"))
                        with patch("sys.argv", ["fingerprint.py", "--check"]):
                            self.assertEqual(1, fingerprint.main())

    def test_unterminated_block_comment_fails_closed(self):
        with self.assertRaisesRegex(SystemExit, "unterminated block comment"):
            member_body(
                "public int Optimize(int x) { /* }", "Optimize", "service.cs"
            )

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

    def test_gate_detects_changes_in_storage_helpers(self):
        service = "catalog/services/AzureBlobStorageService.cs"
        mutations = {
            "GetExperimentContentStreamAsync": (
                "{containerName}_{blobNameWithoutExt}_{sanitizedETag}{blobExt}",
                "{containerName}_{blobNameWithoutExt}{blobExt}",
            ),
            "TryGetCachedFileStream": (
                "File.ReadAllBytes(cachedFilePath)",
                "File.ReadAllBytes(otherPath)",
            ),
            "DownloadToMemoryAsync": (
                "Conditions = new BlobRequestConditions { IfMatch = etag },",
                "Conditions = new BlobRequestConditions(),",
            ),
            "DownloadAndCacheBlobAsync": (
                "DownloadToMemoryAsync(appendBlobClient, true, etag, cancellationToken)",
                "DownloadToMemoryAsync(appendBlobClient, false, etag, cancellationToken)",
            ),
            "UpdateExperimentMetadataAsync": (
                "new BlobRequestConditions { IfMatch = properties.Value.ETag }",
                "new BlobRequestConditions()",
            ),
            "AddStorageRecord": (
                "// ensure experiment is not being optimized\n        await",
                "// ensure experiment is not being optimized await",
            ),
        }
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for path, _ in fingerprint.MODELLED:
                target = root / path
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(fingerprint.ROOT / path, target)
            source = root / service
            original = source.read_text()
            with (
                patch.object(fingerprint, "ROOT", root),
                patch.object(fingerprint, "FINGERPRINT", root / "code.fingerprint"),
                contextlib.redirect_stdout(io.StringIO()) as output,
            ):
                with patch("sys.argv", ["fingerprint.py", "--update"]):
                    self.assertEqual(0, fingerprint.main())
                for member, (before, after) in mutations.items():
                    with self.subTest(member=member):
                        body = member_body(original, member, service)
                        self.assertEqual(1, body.count(before))
                        source.write_text(original.replace(body, body.replace(before, after)))
                        output.seek(0)
                        output.truncate()
                        with patch("sys.argv", ["fingerprint.py", "--check"]):
                            self.assertEqual(1, fingerprint.main())
                        self.assertIn(f"{service}#{member}", output.getvalue())
                        source.write_text(original)

    def test_gate_detects_whitespace_changes_inside_literals(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            source = root / "service.cs"
            original = 'public void Optimize() { Save("phase  complete"); }'
            source.write_text(original)
            with (
                patch.object(fingerprint, "ROOT", root),
                patch.object(fingerprint, "MODELLED", [("service.cs", "Optimize")]),
                patch.object(fingerprint, "FINGERPRINT", root / "code.fingerprint"),
                contextlib.redirect_stdout(io.StringIO()),
            ):
                with patch("sys.argv", ["fingerprint.py", "--update"]):
                    self.assertEqual(0, fingerprint.main())
                source.write_text(original.replace("phase  complete", "phase complete"))
                with patch("sys.argv", ["fingerprint.py", "--check"]):
                    self.assertEqual(1, fingerprint.main())
