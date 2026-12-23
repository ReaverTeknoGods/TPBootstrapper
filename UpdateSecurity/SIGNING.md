# Update catalog publisher

This tool takes a trusted local inventory. It never retrieves packages or credentials from GitHub. Before first rollout, recover the exact previously approved artifacts from the release archive and compare their stored release receipts. Leave any package without trusted provenance disabled pending review. Do not automate signing based on the contents of a remote release.

## Provision once

Build the tool from a reviewed checkout in a clean directory.

```powershell
dotnet build .\UpdateSecurity\Signer\TPUpdateSigner.csproj -c Release
$signer = (Resolve-Path .\UpdateSecurity\Signer\bin\Release\net8.0\TPUpdateSigner.dll).Path
```

Run key generation on the isolated signing host in a pre-existing directory accessible only to its signing account. Set `TP_UPDATE_KEY_PASSWORD` from the protected secret store for this process only. Use a high-entropy random password, at least 20 characters. Keep it separate from the encrypted private key. Back up both securely. Never pass either to a client build, untrusted job, artifact upload or log.

```powershell
dotnet $signer keygen D:\Signing\updates.pem D:\Signing\release.pub
if ($LASTEXITCODE) { throw "Key generation failed" }
```

Retain the printed SHA-256 fingerprint through a trusted administrative channel. Only distribute the 384-byte `release.pub` to client builds. Check its SHA-256 against the approved fingerprint in each clean build, then supply the absolute file path as `TPUpdatePublicKeyFile`. The optional manual 2.0 CI workflow uses the base64 encoding of the same public bytes in the repository variable `TP_UPDATE_PUBLIC_KEY_B64`. No private update key belongs in that workflow.

## Inventory

For each release and daily refresh, use a fresh staging directory and a complete UTF-8 JSON array named `inventory.json`. Each row has the five properties below, spelled exactly as shown. This is a format example for one component, not a complete catalog.

```json
[
  {
    "Platform": "windows",
    "Component": "TeknoModel2",
    "Version": "0.1.0.59",
    "Url": "https://github.com/teknogods/TeknoParrot/releases/download/TeknoModel2/TeknoModel2_0.1.0.59.zip",
    "Path": "approved/TeknoModel2_0.1.0.59.zip"
  }
]
```

`Path` is either absolute or relative to the inventory directory. It points at the final archive or APK after protection, platform signing and packaging. Only the size and hash of its contents enter the catalog. Keep all files immutable during signing, verification and publication. Use the same original URL as the clients receive. The component ID follows the client, even when a release tag differs.

| Platform | Component ID | Artifact |
| --- | --- | --- |
| windows | TeknoParrotUI | Classic 1.0 ZIP with matching patcher |
| windows | TeknoParrotUI-net8 | UI 2.0 win-x64 ZIP with matching patcher |
| linux | TeknoParrotUI-net8 | UI 2.0 linux-x64 ZIP with matching patcher |
| windows | TPBootstrapper | Signed installer EXE inside the final installer ZIP |
| windows | Desktop component name | Each supported core, emulator, optional tool and native runtime ZIP |
| linux | Local component name such as TeknoModel2 | Native archive, even when its release tag is TeknoModel2-linux |
| android | Exact local releaseTag such as TeknoParrotUI-android or TeknoModel2-android | Final signed ARM64 APK, four-part version from APK filename |
| windows | XDelta3 | Version 1.0.0.0 at `https://nzgamer41.win/TeknoParrot/TPRedists/xdelta3.zip` |
| windows | DiscordRPC | Version 3.4.0.0 at `https://github.com/discordapp/discord-rpc/releases/download/v3.4.0/discord-rpc-win.zip` |

Reject duplicate or missing expected rows, unexpected package substitutions and downgrades in the build pipeline. The signer checks its input, but only the build server knows which components should be present. Make the inventory from reviewed build outputs and trusted receipts, including unchanged packages.

## Sign and verify

```powershell
$pub = 'D:\Signing\release.pub'
$index = Join-Path $stage 'inventory.json'
$catalog = Join-Path $stage 'updates-v1.tpm'
dotnet $signer sign D:\Signing\updates.pem $pub $index $catalog
if ($LASTEXITCODE) { throw "Catalog signing failed" }
dotnet $signer verify $pub $index $catalog
if ($LASTEXITCODE) { throw "Catalog verification failed" }
```

The output path must be new. Signing validates the serialized catalog with the client parser. Verification checks the signature, time window and every inventory row again from local files. Use a separate read-only verifier with just the approved public file. Compare the approved inventory with the discovery feed. A successful check against an incomplete operator-supplied inventory cannot prove package coverage.

## Rollout and recovery

Stage all packages privately. Rehearse a clean installation, migration, upgrades and a rejected substitution. Enable catalog publication only after approval. Publish only `updates-v1.tpm` as the fixed asset on the dedicated `teknogods/TeknoParrot` release tag `TPUpdateManifest`. Use an explicit release tag excluded from latest-release selection. Fetch the published catalog at the URL in [README](README.md) and run the same verify command against the downloaded file. Verify each promoted package matches the signed hash. Allow for propagation between the website and GitHub. A mismatch blocks installation until the entries agree.

Older clients cannot authenticate the first transition. Provide an independently authenticated first installer or upgrade, and verify the initial package and patcher through an existing trusted distribution channel. Keep classic migration approvals, OS signatures, normal package checks and release policies in force. Test a full round-trip before enabling broad rollout.

Regenerate daily even with no package changes. Serialize publications, use a synchronized UTC clock, and ensure each new catalog has a later issue time. Alert if refresh fails or less than 48 hours of validity remain. On recovery publish a newly timestamped catalog from the last approved inventory. Do not restore old catalog bytes, disable verification or regenerate the key on each build. The embedded public key must remain stable. A key change needs an authenticated client transition.
