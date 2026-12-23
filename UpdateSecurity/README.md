# Signed package updates

The website feed still discovers available versions. A separate signed catalog authorizes the exact installable bytes. All three clients and both desktop patchers must share one trusted public key. The publisher instructions and signing utility are under `TPBootstrapper/UpdateSecurity` in the installer repository.

## Build

Supply an absolute `TPUpdatePublicKeyFile` MSBuild property or environment variable. This is the raw 384-byte big-endian RSA-3072 public modulus, with exponent 65537. Keep the signing key and its password entirely outside client builds. A Release build requires the public file. A Debug build with no key cannot install updates. Clean and rebuild all client projects after changing the key, including ParrotPatcher. A 2.0 desktop patcher must be an uncompressed single-file build.

## Wire format

Fetch `https://github.com/teknogods/TeknoParrot/releases/download/TPUpdateManifest/updates-v1.tpm`. The file is ASCII with LF line endings, followed by one binary 384-byte RSA PKCS#1 v1.5 signature over the complete text using SHA-256. There is no signature delimiter or byte-order mark. Separate fields with one tab. Include the last LF in the signed bytes.

* Header fields are `TP-UPDATES/1`, issued UTC Unix seconds, and expiry UTC Unix seconds.
* Each following row contains platform, component ID, four-part version, byte length, 64 hex characters of SHA-256, and original HTTPS asset URL. Platform is `windows`, `linux` or `android`. Only one row is allowed per platform and case-insensitive component ID.
* Use the original download URL exactly, including tag and filename casing. Redirect destinations are temporary and do not belong in the catalog.
* The maximum is 4,096 packages, 1 MiB total, a 14-day lifetime and five minutes of future clock tolerance. The publisher issues seven-day catalogs. Each user profile records the latest accepted issue time per key in its local application data under `TeknoParrot/UpdateTrust`. Older snapshots are rejected even before expiry. Issue distinct snapshots in strictly increasing seconds.
* Both desktop patchers accept only named, staged archives with a signed `.tpm` sidecar and verify the open archive again before extraction. Android retains its existing APK identity, signing and version checks. A missing or invalid signature stops installation. Update discovery, unrelated optional reference data and local backup recovery do not require the signing service.

## Tests

Use `TestSupport/New-TestKey.ps1 -OutDir <new-temporary-directory>` outside the checkout. Build test projects with `-p:TPUpdatePublicKeyFile=<absolute-path-to-TestKey.pub>` and set `TP_TEST_UPDATE_KEY` to the temporary `TestKey.xml` only for the tests. Use a separate temporary user data directory for tests (`LOCALAPPDATA` on Windows or `XDG_DATA_HOME` on Linux). Delete the disposable test pair when finished. Never distribute test builds. The XML signing helper is linked only into tests.
