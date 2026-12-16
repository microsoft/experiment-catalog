import contextlib
import io
import shutil
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import fingerprint


class FingerprintTests(unittest.TestCase):
    def test_block_comments_do_not_truncate_body(self):
        for comment in ("/* } */", "/* { */", "/*\n } // {\n */"):
            with self.subTest(comment=comment):
                source = f"public int Filter() {{ {comment} return 1; }}"
                body = fingerprint.member_body(source, "Filter", "test.cs")
                self.assertIn("return 1;", body)
                self.assertNotEqual(
                    body, fingerprint.member_body(source.replace("return 1", "return 2"), "Filter", "test.cs")
                )

    def test_unterminated_block_comment_fails_closed(self):
        with self.assertRaisesRegex(SystemExit, "unterminated block comment"):
            fingerprint.member_body("public int Filter() { /* }", "Filter", "test.cs")

    def test_expression_body_and_field_include_initializers(self):
        source = '''
public static readonly string[] names = ["accuracy", "precision"];
private static bool Check(Metric m) => m.Value is not null;
public void Other() { }
'''
        self.assertIn('"precision"', fingerprint.field_body(source, "names", "test.cs"))
        body = fingerprint.member_body(source, "Check", "test.cs")
        self.assertIn("m.Value is not null;", body)
        self.assertNotIn("Other", body)

    def test_gate_detects_dependencies_and_significant_whitespace(self):
        mutations = (
            ("catalog/models/Experiment.cs",
             "IsClassificationOrRetrieval(Metric metric) =>\n        metric.Classification is not null || metric.Retrieval is not null",
             "IsClassificationOrRetrieval(Metric metric) =>\n        metric.Classification is null || metric.Retrieval is not null",
             "#IsClassificationOrRetrieval"),
            ("catalog/models/Experiment.cs", '["accuracy", "precision", "recall", "f1"]',
             '["accuracy", "precision", "recall", "f1", "score"]', "#namesIndicatingClassification"),
            ("catalog/models/AddResultRequest.cs", "classifications.Contains(str)",
             "!classifications.Contains(str)", "catalog/models/AddResultRequest.cs"),
            ("catalog/models/Experiment.cs", "if (x.Ref is null) return !hasIncludeTags;",
             '// comment\n                if (x.Ref is null) return !hasIncludeTags;', "#Filter"),
        )
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for path, _ in fingerprint.MODELLED:
                target = root / path
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(fingerprint.ROOT / path, target)
            with (
                patch.object(fingerprint, "ROOT", root),
                patch.object(fingerprint, "FINGERPRINT", root / "code.fingerprint"),
                contextlib.redirect_stdout(io.StringIO()) as output,
            ):
                with patch("sys.argv", ["fingerprint.py", "--update"]):
                    self.assertEqual(0, fingerprint.main())
                for path, before, after, key in mutations:
                    with self.subTest(key=key):
                        file = root / path
                        original = file.read_text()
                        self.assertEqual(1, original.count(before))
                        file.write_text(original.replace(before, after))
                        if key == "#Filter":
                            with patch("sys.argv", ["fingerprint.py", "--update"]):
                                self.assertEqual(0, fingerprint.main())
                            file.write_text(original.replace(before, after.replace("// comment\n                ", "// comment ")))
                        output.seek(0)
                        output.truncate()
                        with patch("sys.argv", ["fingerprint.py", "--check"]):
                            self.assertEqual(1, fingerprint.main())
                        self.assertIn(key, output.getvalue())
                        file.write_text(original)

    def test_gate_detects_literal_whitespace(self):
        source = 'public void Filter() { Save("two  spaces"); }'
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            file = root / "test.cs"
            file.write_text(source)
            with (
                patch.object(fingerprint, "ROOT", root),
                patch.object(fingerprint, "MODELLED", [("test.cs", "Filter")]),
                patch.object(fingerprint, "FINGERPRINT", root / "code.fingerprint"),
                contextlib.redirect_stdout(io.StringIO()),
            ):
                with patch("sys.argv", ["fingerprint.py", "--update"]):
                    self.assertEqual(0, fingerprint.main())
                file.write_text(source.replace("two  spaces", "two spaces"))
                with patch("sys.argv", ["fingerprint.py", "--check"]):
                    self.assertEqual(1, fingerprint.main())


if __name__ == "__main__":
    unittest.main()
