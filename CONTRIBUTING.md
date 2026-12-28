# Contributing

These rules cover every change to this repository. What the package must do is in the LexQ
SDK specification, copied into [spec/SPEC.md](spec/SPEC.md), and how it does that in .NET is
in [CONTRACT.md](CONTRACT.md). The repository holds the client, its contract tests, and
`src/LexQ/Contract.cs`, which `scripts/GenerateContract.cs` writes from `spec/values.json`.
`.github/workflows/release.yml` stages a tagged version on nuget.org.

- No test calls LexQ, and a test that needs a server uses a fake one. A change to how a call
  is sent or read also gets one real call against a live tenant before it lands. Outputs
  pasted into the README or comments come from a real run, and the pull request says which
  run.
- Sanitize pasted output. API keys, tenant IDs, user IDs, and personal data become
  placeholders. Apart from those, decision payloads stay exactly as they came back.
- Apart from `Data`, the properties of `Decision` name only fields LexQ sends, taken from the
  Execution API reference and a real response. What the client's own result adds is in
  [Returning a decision](spec/SPEC.md#returning-a-decision).
- `spec/` holds `SPEC.md` and `values.json`, unchanged copies of one version of the
  specification, and `spec.lock`, which records that version and the SHA-256 of each copy.
  Never edit these files by hand. To report a problem in the specification, open an issue in
  this repository. Maintainers replace the three files together when the package moves to
  another version of the specification, in one pull request that also names that version in
  `CONTRACT.md` and either changes the code and the tests to match or lists in `CONTRACT.md`
  what the code does not do yet. The tests fail when `spec/` does not hold exactly the three
  files, when one of them is not a regular file, when a copy's SHA-256 differs from the lock,
  or when `CONTRACT.md` names a version other than the lock's, names the lock's more than
  once, or leaves it out. Any string written like `v1.2.3` counts as a version, even one
  meant as a tag of this package.
- `spec/values.json` holds the LexQ enums and constants the specification uses, the error
  codes it names, and the defaults. From it, `scripts/GenerateContract.cs` writes every default
  and the LexQ constants the script lists into `src/LexQ/Contract.cs`, and the tests fail when
  that file is not what the script writes. Never edit that file by hand. When a new version of
  the specification adds a default, the script and the tests fail until the script lists it.
- The client uses only what comes with .NET. Add a runtime dependency only with a reason in the
  pull request. Every such package ships into every customer's server, and a build takes one
  version of each package, so the version a customer's application already uses can replace the
  one this client was tested with.
- The packages that the build and the tests use are pinned. The project files name one version
  of each, and a `packages.lock.json` beside each project file lists every package that these
  need, with a hash of its content. The pull request that adds one says why it is needed.
  `dotnet restore --force-evaluate` writes the lock files again. In CI, the restore fails when
  a package differs from its lock file.
- Every compiler warning fails the build, and so does code whose indentation or spacing is off, a
  `using` that the library does not need, or an `await` in the library without `ConfigureAwait`.
- Errors and logging follow [Errors](spec/SPEC.md#errors) in the specification.
- Publish only from a tag. Raise `Version` in `src/LexQ/LexQ.csproj` inside the pull request,
  where a reviewer sees it beside the change that justifies it. Point the README's links to
  this repository's files at the new tag too, because the package carries the README, and
  nuget.org shows it on the package's page. A test fails when the two differ. After the merge,
  once CI has passed on the commit that the merge adds to main, push the matching
  `v<version>` tag on that commit. The release workflow checks that CI passed on the tagged
  commit, that main holds it, and that the tag names the version in `src/LexQ/LexQ.csproj`. It
  then builds, tests, and packs that version, and stages it on nuget.org as a trusted
  publisher once a maintainer approves the run in the `nuget` environment. Approve a run only
  for a tag you pushed, and only after its build job shows that the three checks passed. A
  staged version is not public until a maintainer signs in to nuget.org and promotes it. Never
  upload a build by hand. nuget.org refuses a second upload of a public version, and deleting
  one only hides it from search, so a mistake in one is fixed only by releasing another
  version.
- Pick the version number by what breaks. A change is breaking when a call that used to work
  now fails or does something else, when code that used to compile no longer does, or when a
  program compiled against the previous version no longer runs. That includes removing or
  renaming a public name, changing a type, changing the parameters of a method, even by adding
  an optional one, narrowing the values an argument accepts, and changing a safeguard in a way
  a caller notices. Adding a constant to an enum is breaking too, because a `switch`
  expression that lists every constant throws on the new one. So is raising the minimum .NET
  version. Before `1.0.0`, a breaking change raises the minor number. From `1.0.0` on, it
  raises the major.
- Link only to lexq.io, docs.lexq.io, and public repositories.
- Commit messages take the form `type: description`.

Run commands belong in the README, and the oldest supported .NET version in the README and
`Directory.Build.props`.
