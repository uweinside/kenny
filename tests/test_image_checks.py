import os
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]


class ImageMetadataTests(unittest.TestCase):
    def test_source_label_must_match_the_requested_repository(self):
        with tempfile.TemporaryDirectory() as directory:
            docker = Path(directory) / "docker"
            docker.write_text("""#!/bin/sh
if [ "$1" = create ]; then exit 42; fi
case "$4" in
    *Architecture*) echo linux/amd64 ;;
    *Config.User*) echo 1654 ;;
    *image.version*) echo 1.2.3 ;;
    *image.revision*) echo revision ;;
    *image.source*) echo "$IMAGE_SOURCE" ;;
    *) exit 1 ;;
esac
""")
            docker.chmod(0o755)
            source = "https://github.com/example/kenny"
            env = os.environ | {"PATH": directory + os.pathsep + os.environ["PATH"], "IMAGE_SOURCE": source}
            command = ["sh", str(ROOT / "tools/image-test/checks.sh"), "image", "1.2.3", "revision"]
            matching = subprocess.run(command + [source], env=env, capture_output=True, text=True, check=False)
            self.assertEqual(42, matching.returncode, matching.stdout + matching.stderr)
            mismatched = subprocess.run(command + ["https://github.com/other/kenny"], env=env,
                                        capture_output=True, text=True, check=False)
            self.assertEqual(1, mismatched.returncode)
            self.assertIn("FAIL: source is", mismatched.stdout)
