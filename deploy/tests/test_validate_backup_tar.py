import importlib.util
import io
from pathlib import Path
import tarfile
import tempfile
import unittest


VALIDATOR_PATH = Path(__file__).resolve().parents[1] / "validate-backup-tar.py"
SPEC = importlib.util.spec_from_file_location("validate_backup_tar", VALIDATOR_PATH)
VALIDATOR = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VALIDATOR)


class BackupTarValidationTests(unittest.TestCase):
    def make_archive(self, entries):
        temp = tempfile.NamedTemporaryFile(suffix=".tar.gz", delete=False)
        temp.close()
        with tarfile.open(temp.name, "w:gz") as archive:
            for name, kind, payload in entries:
                info = tarfile.TarInfo(name)
                if kind == "file":
                    info.size = len(payload)
                    archive.addfile(info, io.BytesIO(payload))
                elif kind == "directory":
                    info.type = tarfile.DIRTYPE
                    archive.addfile(info)
                elif kind == "symlink":
                    info.type = tarfile.SYMTYPE
                    info.linkname = payload.decode()
                    archive.addfile(info)
                elif kind == "hardlink":
                    info.type = tarfile.LNKTYPE
                    info.linkname = payload.decode()
                    archive.addfile(info)
                else:
                    info.type = tarfile.FIFOTYPE
                    archive.addfile(info)
        self.addCleanup(Path(temp.name).unlink, missing_ok=True)
        return temp.name

    def test_accepts_regular_files_and_directories(self):
        path = self.make_archive([
            ("skins/", "directory", b""),
            ("skins/player.png", "file", b"png-data"),
        ])
        VALIDATOR.validate(path)

    def test_accepts_gnu_tar_dot_root_format_used_by_backup_script(self):
        path = self.make_archive([
            ("./", "directory", b""),
            ("./skins/player.png", "file", b"png-data"),
        ])
        VALIDATOR.validate(path)

    def test_accepts_dot_root_entry_written_by_python_tarfile(self):
        path = self.make_archive([
            (".", "directory", b""),
            ("./skins/player.png", "file", b"png-data"),
        ])
        VALIDATOR.validate(path)

    def test_rejects_absolute_and_traversal_paths(self):
        for name in ("/etc/passwd", "../outside", "skins/../../outside", "skins//file", "skins/./file"):
            with self.subTest(name=name):
                path = self.make_archive([(name, "file", b"x")])
                with self.assertRaises(ValueError):
                    VALIDATOR.validate(path)

    def test_rejects_links_special_files_and_duplicate_paths(self):
        for kind in ("symlink", "hardlink", "fifo"):
            with self.subTest(kind=kind):
                archive = self.make_archive([("unsafe-entry", kind, b"../../outside")])
                with self.assertRaises(ValueError):
                    VALIDATOR.validate(archive)
        duplicate = self.make_archive([
            ("skins/player.png", "file", b"first"),
            ("skins/player.png", "file", b"second"),
        ])
        with self.assertRaises(ValueError):
            VALIDATOR.validate(duplicate)

    def test_rejects_file_directory_path_conflicts(self):
        file_parent = self.make_archive([
            ("data", "file", b"file"),
            ("data/child", "file", b"child"),
        ])
        with self.assertRaises(ValueError):
            VALIDATOR.validate(file_parent)
        file_after_child = self.make_archive([
            ("data/child", "file", b"child"),
            ("data", "file", b"file"),
        ])
        with self.assertRaises(ValueError):
            VALIDATOR.validate(file_after_child)

    def test_rejects_expansion_budget_overflow(self):
        old_limit = VALIDATOR.MAX_EXPANDED_BYTES
        try:
            VALIDATOR.MAX_EXPANDED_BYTES = 3
            path = self.make_archive([("data", "file", b"four")])
            with self.assertRaises(ValueError):
                VALIDATOR.validate(path)
        finally:
            VALIDATOR.MAX_EXPANDED_BYTES = old_limit


if __name__ == "__main__":
    unittest.main()
