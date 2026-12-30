# LeanSteady.Aspire NuGet verification and publishing

[한국어](aspire-nuget.ko.md)

The `LeanSteady Aspire NuGet` workflow builds and tests `LeanSteady.Aspire` `0.1.0-alpha.3`. By default, it stops after verification and retains the Release nupkg and test results in GitHub Actions. The [alpha.3 guest asset prerelease](https://github.com/rkttu/LeanSteady/releases/tag/v0.1.0-alpha.3-aspire-assets) supplies the prepared kernel and service ZIPs that the test AppHosts use.

## Workflow runs and release triggers

The workflow verifies relevant pushes to `main` and pull requests targeting `main`. Its manual `publish` input defaults to `false`. GitHub exposes manual dispatch once the workflow file is on the default branch. The publish job requires an explicit `publish: true` dispatch on `rkttu/LeanSteady`'s `main` branch. These events and conditions appear in the [workflow file](../.github/workflows/aspire-nuget.yml) and follow GitHub's [manual workflow rules](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_dispatch).

The kernel bundle workflow serves the CLI and kernel release path. A matching version tag push can attach its verified release assets. The updated workflow excludes `v*-aspire-assets` tags, and manual dispatch verifies the kernel bundle without attaching release files. The [earlier alpha.3 asset-tag run](https://github.com/rkttu/LeanSteady/actions/runs/52690904476) used the older, broader trigger. GitHub retains the old workflow at that tag and uses the original revision when rerunning the old job. Use a current branch for manual kernel verification. [Kernel bundle workflow](../.github/workflows/kernel-bundle.yml), [workflow rerun behavior](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/re-run-workflows-and-jobs).

## Package identity and consumer evidence

The pack job builds `LeanSteady.Aspire.0.1.0-alpha.3.nupkg` once per run attempt with .NET SDK 10.0.405. Preflight checks the package metadata, documentation, license notices, dependencies, file inventory, and all five RID payloads. It records the ID and version status from the public NuGet.org index, which includes unlisted versions. A publishing request for this first release requires an unused ID. Dry runs can continue to verify the local package after the ID is registered. Preflight also checks GitHub release metadata for the guest ZIPs and corresponding source archives. [Package Base Address API](https://learn.microsoft.com/en-us/nuget/api/package-base-address-resource), [guest asset pins](../src/LeanSteady.Aspire.Runner/prepared-assets.json).

Three consumer jobs download that package. Each restores the package into a fresh NuGet package directory and builds an independent AppHost outside the checkout. The jobs compare SHA-256, check that the AppHost's `PATH` resolves neither Node.js nor npm, and exercise both guests with an empty cache and the public ZIPs. They test valid and invalid credentials, Redis and PostgreSQL round trips, graceful shutdown, and cache reuse. The runtime jobs cover `win-x64`, `linux-x64`, and `osx-arm64`. Package inspection covers `linux-arm64` and `osx-x64` as well. [Consumer verification](../samples/LeanSteadyAspire/).

The run's **Artifacts** section contains `leansteady-aspire-nupkg-<attempt>` with the nupkg, `SHA256SUMS`, and `preflight.json`. Each `leansteady-aspire-consumer-<RID>-<attempt>` contains `verification.json`. Use the results and checksum from the same attempt. A full rerun gives the new attempt its own package and reports. [Downloading workflow artifacts](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/download-workflow-artifacts).

To repeat the consumer check from the repository root, extract the package artifact into a directory of your choice and pass that directory and the pack job's SHA-256 to the verifier. The verifier creates the independent consumer and restores its dependencies from NuGet.org. [Consumer verification script](../samples/LeanSteadyAspire/Verify.ps1).

```powershell
$feed = (Resolve-Path './leansteady-aspire-nupkg-1').Path
$expectedSha256 = 'SHA256_FROM_THE_PACK_JOB_SUMMARY'
pwsh -NoProfile -File ./samples/LeanSteadyAspire/Verify.ps1 -Feed $feed -ExpectedPackageSha256 $expectedSha256
```

## GitHub environment protection

In `rkttu/LeanSteady`, open **Settings**, select **Environments**, and create `nuget.org`. Enable **Required reviewers** and add the release reviewer. Clear **Allow administrators to bypass configured protection rules**. Choose **Selected branches and tags**, add one **Branch** rule for `main`, and save the protection rules. If a second maintainer will review deployments, **Prevent self-review** keeps the dispatcher's approval from counting. GitHub requires one configured reviewer to approve the deployment. [Managing environments](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments#creating-an-environment).

Add the environment variable `NUGET_USER` with the profile name of the NuGet.org account that creates the Trusted Publishing policy. Use the profile name shown on NuGet.org even if the same person's GitHub login or sign-in email differs. The variable identifies the account. GitHub issues the OIDC token to the publish job, and NuGet.org issues its one-hour API key just before the push. [Trusted Publishing setup](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing#github-actions-setup), [NuGet Login action](https://github.com/NuGet/login).

## NuGet.org policy for the first package version

Sign into NuGet.org with the intended publishing account and open **Trusted Publishing** from its profile menu. Choose the owner that will own `LeanSteady.Aspire`. The Gallery requires that the account or an organization it belongs to already own a package to create a Trusted Publishing policy. An eligible owner can create a policy for a new ID using the new-package push scope. Confirm owner eligibility in the Gallery before planning the first upload. [Gallery policy form](https://github.com/NuGet/NuGetGallery/blob/e7340a6efd1b81e20fbd6d1406575009b6685d80/src/NuGetGallery/Views/Users/TrustedPublishing.cshtml), [NuGet policy ownership](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing#policy-ownership).

| Policy field | Value |
| --- | --- |
| Publisher | GitHub Actions |
| Repository owner | `rkttu` |
| Repository | `LeanSteady` |
| Workflow file | `aspire-nuget.yml` |
| Environment | `nuget.org` |
| Scope for the first package version | Push new packages and package versions |
| Glob Patterns and Packages | `LeanSteady.Aspire` |

Use the workflow filename as shown in the table. After the first version is public under the intended owner, a policy limited to new versions of that package gives future runs narrower rights. If NuGet.org shows a temporary activation, check whether the seven-day window is still open. A successful publish within the window lets NuGet.org bind the policy to the GitHub repository and owner IDs. [NuGet policy scopes](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing#select-scopes), [pending policy activation](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing#policies-pending-full-activation).

## Review of the exact candidate before publishing

1. Run `LeanSteady Aspire NuGet` on `main` with `publish` off and inspect the preflight and three consumer results.
2. For an authorized release, run the same workflow on `main` with `publish` on. Review that run's commit, the nupkg's SHA-256, and the three successful consumer reports once the `nuget.org` deployment requests approval.
3. In **Review deployments**, select `nuget.org` and choose **Approve and deploy** if the candidate matches the intended release. The publish job checks the run's approval, revalidates the same nupkg, and checks for a duplicate version before pushing that file through Trusted Publishing. [GitHub deployment reviews](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/review-deployments).

After a successful push and registry validation, confirm the version and owner and restore the exact version from the public feed. NuGet.org repository-signs uploaded packages, so save the Actions checksum as evidence of the submitted file. [Package page](https://www.nuget.org/packages/LeanSteady.Aspire/), [NuGet package validation and publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/publish-a-package), [repository signing](https://learn.microsoft.com/en-us/nuget/reference/signed-packages-reference).

## Verification scope

The dry run covers package inspection, public guest asset availability, and the three AppHost runtime targets. The first token exchange and upload require the protected GitHub environment and an eligible NuGet.org policy. The guest source bundles and licensing notices are available with the public guest assets. [Alpha.3 guest assets](https://github.com/rkttu/LeanSteady/releases/tag/v0.1.0-alpha.3-aspire-assets), [local guest setup and cache behavior](aspire.md).
