"""Fail closed on unpatched .NET 10 runtimes in a built container (CVE-2026-128145)."""
import re
import subprocess
import sys

MIN_PATCH = 16
FAMILIES = ("Microsoft.NETCore.App", "Microsoft.AspNetCore.App")


def validate_runtimes(output):
    versions = {}
    for line in output.splitlines():
        parts = line.split(maxsplit=2)
        if not parts or parts[0] not in FAMILIES:
            continue
        family = parts[0]
        if (len(parts) != 3 or not re.fullmatch(r"\[[^\r\n]+\]", parts[2])
                or family in versions):
            raise ValueError("Missing or ambiguous runtime evidence")
        match = re.fullmatch(r"10\.0\.(0|[1-9][0-9]{0,5})", parts[1])
        if not match or int(match.group(1)) < MIN_PATCH:
            raise ValueError("Expected a patched stable .NET 10.0 runtime")
        versions[family] = parts[1]
    if set(versions) != set(FAMILIES):
        raise ValueError("Missing required .NET runtime")
    return versions


def docker_output(*args):
    return subprocess.run(["docker", *args], check=True, capture_output=True,
                          text=True, timeout=60).stdout


def check_image(image):
    image_id = docker_output("image", "inspect", "--format", "{{.Id}}", image).strip()
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", image_id):
        raise ValueError("Invalid image identity")
    output = docker_output("run", "--rm", "--pull=never", "--network=none",
                           "--entrypoint", "dotnet", image_id, "--list-runtimes")
    return image_id, validate_runtimes(output)


def main(images):
    if not images:
        print("No container images specified", file=sys.stderr)
        return 1
    for image in images:
        try:
            image_id, versions = check_image(image)
        except (ValueError, OSError, subprocess.SubprocessError):
            print("Container runtime qualification failed", file=sys.stderr)
            return 1
        print(image_id, *(f"{name}={versions[name]}" for name in FAMILIES))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
