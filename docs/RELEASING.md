# Releasing

## Making a release

1. Make sure `main` is green in CI.
2. Tag and push:
   ```bash
   git tag -a v1.0.0 -m "Ultimate Programming Tester 1.0.0"
   git push origin v1.0.0
   ```
3. The **Release** workflow tests everything, then builds self-contained packages for
   Windows x64, Linux x64 and Linux arm64, signs the Windows programs (when signing is set up),
   writes `SHA256SUMS.txt`, records GitHub build provenance and creates a **draft** release.
4. Open the draft on GitHub (Releases), check it, and press **Publish release**.

The version shown in the app (window title, under the logo) and in the files comes from the tag.
Pre-releases work too: `v1.1.0-rc.1`.

## What users get

| File | Contents |
|---|---|
| `UltimateProgrammingTester-<version>-win-x64.zip` | Unzip anywhere, start `UltimateProgrammingTester.exe`. No installation, no admin rights. |
| `UltimateProgrammingTester-<version>-linux-x64.tar.gz` / `-linux-arm64` | Extract, run `./UltimateProgrammingTester`; `./install-desktop-entry.sh` adds it to the application menu. |
| `SHA256SUMS.txt` | Checksums of all packages. |

Every package also contains the command-line version `upt`. Nothing else needs to be installed:
the .NET runtime is included and language toolchains are downloaded by the app itself.

Users can verify a download (the `gh attestation` check is available once the repository is public —
GitHub does not offer build provenance for private repositories on this plan, so the workflow skips it until then):
```bash
sha256sum -c SHA256SUMS.txt --ignore-missing
gh attestation verify UltimateProgrammingTester-1.0.0-win-x64.zip --repo SemBricks/UltimateProgrammingTester
```

## Code signing (Windows) — optional

Releases are currently **unsigned** (no paid signing service). Windows SmartScreen then shows
"Windows protected your PC" on first start; users click *More info → Run anyway*. The release notes explain
this and how to check the checksum. Free alternatives if this becomes a problem: publishing through the
Microsoft Store (the Store signs the app; individual developer accounts are free) or, if the project is ever
open-sourced, the free SignPath Foundation programme.

The pipeline already supports paid signing; it switches on by itself when the variables below are set.

### Setting up Azure Artifact Signing

Without a signature Windows SmartScreen shows "Unknown publisher" warnings. Signing uses
**Azure Artifact Signing** (formerly *Trusted Signing*): Microsoft keeps the signing key in its own
hardware, GitHub signs in with a short-lived token (no password or certificate file is stored anywhere),
and the certificate name shown to users is the validated company name.
Cost: the Basic plan, about US$10 per month. Available to organisations in the EU, UK, USA and Canada.

1. **Azure subscription** — use an existing one or create one; register the resource provider
   `Microsoft.CodeSigning` (Subscription → Resource providers).
2. **Artifact Signing account** — Azure portal → *Artifact Signing accounts* → Create
   (for example region *West Europe*, Basic plan). Note the **account name** and the **account URI**
   (for West Europe: `https://weu.codesigning.azure.net/`).
3. **Identity validation** — in the account: *Identity validations* → New → *Organization*, *Public*.
   Enter the SemBricks company details exactly as registered (Chamber of Commerce). Microsoft checks
   them; this can take a few working days and may ask for documents.
4. **Certificate profile** — when validation is done: *Certificate profiles* → Create → *Public Trust*,
   pick the validation. Note the **profile name**.
5. **App registration for GitHub** — Microsoft Entra ID → *App registrations* → New
   (e.g. `upt-github-signing`). Note the **Application (client) ID** and **Directory (tenant) ID**.
   Then *Certificates & secrets* → *Federated credentials* → Add → *GitHub Actions deploying Azure resources*:
   organisation `SemBricks`, repository `UltimateProgrammingTester`, entity type **Environment**,
   environment `release`. (No client secret is needed.)
6. **Permission to sign** — open the certificate profile → *Access control (IAM)* → Add role assignment →
   **Artifact Signing Certificate Profile Signer** (older name: *Trusted Signing Certificate Profile Signer*)
   → the app registration from step 5.
7. **GitHub settings** (repository → Settings):
   - *Environments* → `release` (created by the first run, or create it) → *Deployment branches and tags*:
     **Selected branches and tags**, add the tag rule `v*`. Optionally add yourself as required reviewer,
     so every release waits for your click before it can be signed.
   - *Secrets and variables → Actions → Variables* (these are identifiers, not secrets):

     | Variable | Value |
     |---|---|
     | `AZURE_CLIENT_ID` | Application (client) ID from step 5 |
     | `AZURE_TENANT_ID` | Directory (tenant) ID from step 5 |
     | `AZURE_SUBSCRIPTION_ID` | the subscription from step 1 |
     | `SIGNING_ENDPOINT` | account URI from step 2, e.g. `https://weu.codesigning.azure.net/` |
     | `SIGNING_ACCOUNT` | account name from step 2 |
     | `SIGNING_PROFILE` | certificate profile name from step 4 |

As soon as `SIGNING_ENDPOINT` is set, releases are signed and the workflow checks the signatures
(`Get-AuthenticodeSignature`); until then releases are built unsigned and the release notes say so.

Signed are our own files: `UltimateProgrammingTester.exe/.dll`, `upt.exe/.dll`, `UltimateTests.Core.dll`
(the .NET runtime files in the package are already signed by Microsoft).
