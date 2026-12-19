# Contributing

Developer Control Tower is a focused Windows desktop execution console. Changes
should reduce cognitive load, improve trust in repository state, or shorten the
path into work.

## Development

Requirements:

- Windows 10 or 11;
- the .NET SDK selected by `global.json`;
- Git;
- PowerShell 7 recommended.

```powershell
dotnet restore DeveloperControlTower.sln --locked-mode
dotnet build DeveloperControlTower.sln -c Release --no-restore
dotnet test DeveloperControlTower.sln -c Release --no-restore
```

### NuGet updates

After changing dependencies, refresh the solution and both self-contained
Windows release graphs, then verify the result:

```powershell
.\Restore-Dependencies.ps1 -UpdateLocks
git diff --stat
.\Restore-Dependencies.ps1
.\Test-ThirdPartyNotices.ps1
```

On a Dependabot NuGet PR with a failed locked restore, CI also attempts to
generate a `dependency-locks` artifact. As an alternative to `-UpdateLocks`,
review the extracted `dependency-locks.patch` and run `git apply --check`
then `git apply` with the patch path on the matching PR revision. CI never
pushes changes or replaces the failed check with an unlocked build.

For shipped packages, review the upstream licence and update the version,
licence attribution and tagged source link in `THIRD_PARTY_NOTICES.md`.
The check compares the table and link versions with both Desktop release
graphs and the runtime licence directory; it does not verify licence terms.
Commit the reviewed changes together and rerun the locked checks.

### Release packages

To prove the x64 and ARM64 release packages locally:

```powershell
.\Build-ReleasePackages.ps1
```

## Change risk

After the locked solution restore, run `.\Measure-ChangeRisk.ps1 -Check`
with PowerShell 7. This runs both test projects in Debug for local source
symbols, independent of the locked Release build. It writes method scores to
`.artifacts\change-risk\scores.csv`. Omit `-Check` to measure without the gate.

Coverage is the union of executable source lines across both runs. The scope
is production C#, excluding auto-properties, generated files and XAML.
Complexity (CC) is one plus the extra outcomes per decision in OpenCover,
not the raw Coverlet branch count. CRAP = CC + CC² × (1 − coverage)³, using
coverage as a fraction. Compiler-generated state machines can affect CC.

CI limits the total counts at CRAP >=30, CRAP >=100 and CC >=30. Reduce the
limits as improvements prove stable. These are aggregate budgets, not a
substitute for reviewing individual methods. Test observable outcomes and
failure paths first; even full coverage cannot reduce CRAP below CC.

## Pull requests

- Keep changes small and complete.
- Add or update tests for behavior changes.
- Do not commit portfolio data, logs, credentials, private assets, or
  machine-specific paths.
- Do not add background services, planning dashboards, sprint tracking,
  collaboration features, or hidden synchronization.
- Pin every GitHub Action to a full immutable commit SHA.
- Never use `pull_request_target`.
- Explain user-visible behavior and security implications in the PR.

All contributions are provided under the repository's MIT licence.
