"""Prepare pinned PP-OCRv6 small ONNX resources without installing Paddle."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import zipfile


ROOT = Path(__file__).resolve().parents[2]
PACKAGE = "onnxocr-ppocrv6==0.0.1"
WHEEL = "onnxocr_ppocrv6-0.0.1-py3-none-any.whl"
WHEEL_SHA256 = "0574fe622a0be6a1017bb04c3941ed5efd6740fd2388a6b8041a5acee882678d"
MODEL_PREFIX = "onnxocr/models/ppocrv6/small/"
FILES = {
    "det.onnx": ("det/det.onnx", "d73e0058b7a8086bbd57f3d10b8bcd4ff95363f67e06e2762b5e814fe9c9410e"),
    "rec.onnx": ("rec/rec.onnx", "5435fd747c9e0efe15a96d0b378d5bd157e9492ed8fd80edf08f30d02fa24634"),
    "characters.txt": ("ppocrv6_dict.txt", "b5f2bfe2bdd9448429e3e82b51c789775d9b42f2403d082b00662eb77e401c5d"),
}


def stage(wheel, destination):
    with wheel.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != WHEEL_SHA256:
            raise ValueError(f"SHA-256 mismatch for {wheel.name}")
    contents = {}
    entries = []
    with zipfile.ZipFile(wheel) as archive:
        for filename, (member, expected) in FILES.items():
            content = archive.read(MODEL_PREFIX + member)
            if hashlib.sha256(content).hexdigest() != expected:
                raise ValueError(f"SHA-256 mismatch for {filename}")
            contents[filename] = content
            entries.append({"path": filename, "bytes": len(content), "sha256": expected,
                            "wheel_member": MODEL_PREFIX + member})
        contents["LICENSE"] = archive.read("onnxocr_ppocrv6-0.0.1.dist-info/licenses/LICENSE")
        upstream = json.loads(archive.read(MODEL_PREFIX + "manifest.json"))
    manifest = {
        "schema_version": 1,
        "model": "PP-OCRv6 small",
        "license": "Apache-2.0",
        "license_file": "LICENSE",
        "upstream": "https://github.com/PaddlePaddle/PaddleOCR",
        "distribution": {
            "package": PACKAGE,
            "url": "https://pypi.org/project/onnxocr-ppocrv6/0.0.1/",
            "repository": "https://github.com/ok-oldking/OnnxOCR",
            "wheel": WHEEL,
            "sha256": WHEEL_SHA256,
        },
        "files": entries,
        "upstream_manifest": upstream,
        "decoder": {"dictionary_characters": 18708, "ctc_blank_index": 0,
                    "append_space": True, "output_classes": 18710},
    }
    contents["source-manifest.json"] = (json.dumps(manifest, ensure_ascii=False, indent=2) + "\n").encode()
    destination.mkdir(parents=True, exist_ok=True)
    for filename, content in contents.items():
        (destination / filename).write_bytes(content)
    print(f"Staged PP-OCRv6 small resources in {destination}")
    for filename, content in contents.items():
        print(f"  {filename}: {len(content)} bytes, SHA-256 {hashlib.sha256(content).hexdigest()}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", nargs="?", type=Path, default=ROOT / "assets/ocr/ppocrv6-small")
    parser.add_argument("--wheel", type=Path, help="Use the pinned wheel already downloaded locally")
    args = parser.parse_args()
    wheel = args.wheel
    if wheel is None:
        cache = ROOT / "build/ocr-integration"
        cache.mkdir(parents=True, exist_ok=True)
        wheel = cache / WHEEL
        if not wheel.is_file():
            temporary = cache / "pip-tmp"
            temporary.mkdir(exist_ok=True)
            environment = dict(os.environ, TMP=str(temporary), TEMP=str(temporary), TMPDIR=str(temporary))
            subprocess.run([sys.executable, "-m", "pip", "download", "--no-deps", "--no-cache-dir",
                            "--only-binary=:all:", "--dest", str(cache), PACKAGE],
                           env=environment, check=True)
    stage(wheel, args.destination)


if __name__ == "__main__":
    main()
