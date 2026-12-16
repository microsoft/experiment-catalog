import contextlib
import io
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import fingerprint
from fingerprint import member_body


class MemberBodyTests(unittest.TestCase):
    def test_gate_detects_changes_after_block_comments(self):
        declarations = [
            ("public decimal Normalize(decimal x)", "Normalize"),
            ("let difp = $derived.by(() =>", "=let difp"),
        ]
        for declaration, member in declarations:
            for comment in ["/* } */", "/* { */", "/*\n } // {\n */"]:
                with self.subTest(member=member, comment=comment):
                    with tempfile.TemporaryDirectory() as directory:
                        root = Path(directory)
                        source = root / "metric.cs"
                        original = f"{declaration} {{ {comment} return x; }}"
                        source.write_text(original)
                        with (
                            patch.object(fingerprint, "ROOT", root),
                            patch.object(
                                fingerprint, "MODELLED", [("metric.cs", member)]
                            ),
                            patch.object(
                                fingerprint, "FINGERPRINT", root / "code.fingerprint"
                            ),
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
                "public decimal Normalize(decimal x) { /* }",
                "Normalize",
                "metric.cs",
            )
