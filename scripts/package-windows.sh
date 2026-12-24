#!/bin/bash
# Run on the macOS packaging host after the Windows test job has succeeded.
set -euo pipefail
version=$(cat version.txt)
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
[[ "$CHANNEL" == stable || "$CHANNEL" == development ]]
[[ "$BUILD_NUMBER" =~ ^[1-9][0-9]*$ ]]
exe="SpaceTree-$version-$CHANNEL.$BUILD_NUMBER-Windows-x64.exe"
test -s dist/SpaceTree.exe
mv dist/SpaceTree.exe "dist/$exe"
(cd dist && shasum -a 256 "$exe" > "$exe.sha256")
rm -f dist/windows-x64.txt
if [[ -z "${SPARKLE_PRIVATE_ED_KEY:-}" && -z "${SPARKLE_PUBLIC_ED_KEY:-}" ]]; then
    exit 0
fi
: "${SPARKLE_PRIVATE_ED_KEY:?}"
: "${SPARKLE_PUBLIC_ED_KEY:?}"

# Sign a domain-separated manifest, including channel, monotonic build,
# version and the executable digest. Never pass the private key in argv.
manifest=$(mktemp)
trap 'rm -f "$manifest"' EXIT
digest=$(cut -d' ' -f1 "dist/$exe.sha256")
printf 'SpaceTree-Windows-x64|%s|%s|%s|%s\n' "$CHANNEL" "$BUILD_NUMBER" "$version" "$digest" > "$manifest"
signer=".build/dmg/arm64/artifacts/sparkle/Sparkle/bin/sign_update"
signature=$(printf '%s' "$SPARKLE_PRIVATE_ED_KEY" | "$signer" --ed-key-file - -p "$manifest")
unset SPARKLE_PRIVATE_ED_KEY
swift - "$manifest" "$signature" <<'SWIFT'
import Foundation
import CryptoKit
let key = try Curve25519.Signing.PublicKey(rawRepresentation:
    Data(base64Encoded: ProcessInfo.processInfo.environment["SPARKLE_PUBLIC_ED_KEY"]!)!)
let message = try Data(contentsOf: URL(fileURLWithPath: CommandLine.arguments[1]))
guard let signature = Data(base64Encoded: CommandLine.arguments[2]),
      key.isValidSignature(signature, for: message) else {
    fatalError("Windows signature does not match the configured public key")
}
SWIFT
cat "$manifest" > dist/windows-x64.txt
printf '%s\n' "$signature" >> dist/windows-x64.txt
