# Repository tooling

Requires Node.js 24.21 or newer within the 24.x line; CI uses the exact version in
[`.node-version`](../../.node-version). Install the committed lockfiles with `npm ci`.
Install the locked tools and run the lightweight integrity checks from any checkout:

```sh
npm ci --prefix eng/repository --ignore-scripts
npm --prefix eng/repository run check
```

`check` verifies TypeScript types, tooling formatting, local references, that every
third-party action in a workflow is pinned to a full commit SHA, that every job and service
container image is pinned as `name:tag@sha256:digest`, the release workflow's tag selection,
registry publication and announcement, that `Repository integrity` requires the full
validation for every Release Please PR, that the NuGet pack accepts exactly the shipping
packages and their symbols, and the pull-request [title check](#commit-messages).
It also checks that every test project in `Gloaming.slnx` is an Nx project with a `test`
target that matches exactly one suite name pattern; that case needs the root Nx install
(`npm ci --ignore-scripts`) and is skipped outside CI when it is missing, as in
the pre-commit snapshot. It checks suite and namespace names, that a Fast suite declares
each xUnit fixture type once, and that Release Please's
[changelog exclusions](../../docs/releases.md#changelog-selection) list every family directory
that holds no package. `Repository integrity` includes the check, including for
documentation-only PRs. The pre-commit hook runs it for staged documentation, project,
workflow and tooling inputs. The release cases run the workflow's shell with Bash and
coreutils against stub `gh`, `dotnet` and `npm` commands; they do not publish, reach a
registry or execute GitHub's expression engine. The `Repository integrity` case evaluates its
job conditions with a small stand-in that covers only the syntax those conditions use.

## Local commit checks

After installing the repository tooling, install or refresh the Git hooks from the repository root.

```sh
npm exec --offline --prefix eng/repository -- lefthook install
```

The pre-commit hook runs [`check-staged.ts`](check-staged.ts). It copies the staged index
into a temporary directory with `git checkout-index` and checks that snapshot, so partially
staged files are judged by their staged content and unstaged edits are ignored:

- CSharpier checks the snapshot when a staged path is C#, MSBuild, XML or formatter
  configuration.
- `npm --prefix eng/repository run check` runs in the snapshot when a staged path is under
  `eng/repository` or `.github`, a root manifest, Markdown, a project file or `.gitignore`,
  or when the commit deletes a file. The snapshot links the installed `node_modules`.

The checks run without the hook's `GIT_*` variables. `check-staged.ts` itself writes only
the temporary directory and removes it afterwards. That directory isolates the snapshot being
judged; it is not a sandbox. Every staged file that the checks run or load as code runs with
your account and environment. Examples are the `eng/repository` package scripts, sources and
tests, the workflow shell that the release cases execute, formatter configuration and
the dotnet tool manifest that selects CSharpier. Staged tooling can read or change anything
you can, including the linked `node_modules`, so stage only tooling you would run yourself.
Commit-message validation runs separately through commitlint. These checks require the
pinned Node/SDK and restored tools, with no database or broker needed.

Native tests, full-solution style/analyzer verification and package adoption run in CI.
Run relevant checks before review using the
[development commands](../../docs/development.md#repository-checks) and
[test map](../../tests/README.md); committing does not execute those suites.

## Dependency updates

Dependabot groups EF Core, dotnet-ef and Microsoft.Extensions/ASP.NET Core servicing updates
together because EF patch releases can raise their minimum dependency versions. Central package
pins, the Npgsql driver/provider and the EF tool version travel in that update. SDK, Aspire,
telemetry and Testcontainers updates retain their own groups.

Microsoft Agent Framework packages update together so Workflows cannot raise its Agents
dependency above a consumer's central pin. The AI Evaluation packages also update together,
in a group declared before the broader Microsoft.Extensions servicing rule. These groups cover
minor and patch updates; major updates retain individual review.

The `xunit.v3.*` packages update together, majors included. `xunit.v3.mtp-v2` depends on exact
versions of `xunit.v3.assert` and `xunit.v3.extensibility.core`, and the shared test support
libraries reference those two directly, so all three central pins must move as one.

One npm update entry covers the root Nx manifest, the repository tool package and the
published skill package. Nx packages update together; other minor and patch updates share one PR, and
`@types/node` stays on the supported Node 24 line.

Dependabot ignores CSharpier. A formatter version bump reformats sources, which selects
affected tests, so upgrade it deliberately with the reformat in the same PR. CI checks
C# formatting once, from the repository root, on every run.

Dependabot does not update workflow service container images. Each one keeps its readable
tag with the image index digest, so the runner pulls the same image even if the tag moves.
To move an image, choose the tag, take the `Digest` line from the following command, and
replace the tag and digest together:

```sh
docker buildx imagetools inspect postgres:18.6
```

Library project declarations describe the packages their code uses. Review a bot-added
PackageReference against that contract rather than widening architecture assertions to accept
it automatically. Restore, architecture tests and the package-only smoke consumer verify the
resulting graph.

## Local references

`npm --prefix eng/repository run references` discovers the repository from the working
directory. It checks Git-tracked files and non-ignored new files, using their working-tree
contents without staging anything. Deleted indexed files are absent targets. Ignored build
output and empty directories cannot satisfy links to retired source.

The supported checks are deliberately bounded:

- Markdown inline links/images and reference definitions: resolve relative file/directory
  targets, URI encoding and escaped parentheses. Ignore fenced examples, inline code,
  comments, URI schemes and fragment-only links. Paths stay portable inside the repository.
  Fences and code spans follow CommonMark's backtick rules: a backtick in a fence's info
  string does not open a fence, a code span closes only on a backtick run of its exact
  length, and an escaped backtick does not open one. Lines end at LF, CRLF or CR, not at
  Unicode line or paragraph separators, and only spaces and tabs may follow a closing fence
  marker. As GitHub renders links, a destination ends only at a space, tab or line ending;
  other whitespace and control characters are part of it, except that a vertical tab or
  form feed before an inline link's destination is skipped. Outside angle brackets, a
  backslash escapes only ASCII punctuation, as in CommonMark; before any other character,
  including a space or tab that then ends the destination, it is part of the target. Escapes
  are removed before percent-decoding, as GitHub links: `%5C` is a literal backslash, and an
  escaped `#` or `?` still ends the path. A destination in angle brackets ends at the first
  unescaped `>`, where a backslash escapes any character, as GitHub's renderer reads it.
  When an unescaped line ending or `<` comes first there is no link, and the text after the
  `<` is read for links. A destination that
  continues past an escaped line ending is reported instead of checked, and the text after
  its `<` is read too, because GitHub ends it where a block such as a heading interrupts
  the paragraph and strips the next line's indentation. A destination that contains
  another link opener `](` is reported instead of checked, because GitHub renders the inner
  link when the outer one is incomplete. A fence marker inside a block-level HTML comment
  is comment text. A definition destination may start on the next line; a definition
  without one is reported. A definition label may span lines and hold escaped brackets, as
  GitHub reads it; an unescaped bracket ends it. GitHub also ends a label at a blank line,
  but the check reads past one, so such text may be checked although GitHub does not link
  it.
  A local destination containing a character reference such as `&amp;` or `&#46;` is
  reported as unsupported rather than checked, unless a backslash escapes its `&`.
- Native solution/project/props/targets files: check literal ProjectReference, Project Path,
  Import Project and Compile/None/Content/EmbeddedResource/AdditionalFiles Include targets,
  including semicolon lists and linked fixtures. Item element names and a solution's
  Project element match in any case, as MSBuild reads them; Import and attribute names
  match only exactly, because MSBuild rejects other casings. Normalize native backslashes.
  A start tag ends after its quoted attributes, so a quoted `>` does not end it and an
  element name inside a quoted value is not a tag; a start tag that does not match that
  form is reported. Attribute values decode the five predefined XML entities; a value with
  any other `&` is reported as unsupported. Comments, CDATA sections and processing
  instructions are read from the start of the file, so whichever opens first contains the
  others' syntax as text, and none of their contents is read as an element. A file with a
  document type declaration is reported instead of read: an entity value can hold comment
  syntax, and declarations can change the values MSBuild reads. Lines end at LF, CRLF or CR,
  as MSBuild numbers them.
- Symbolic links: read a source only when it is a regular file whose resolved path is inside
  the repository. Report a linked source without reading it, even when it points to an owned
  file or to nothing. A target may be a link, but it must resolve inside the repository, and
  both the referenced path and the file it resolves to must be tracked or non-ignored.
- Encoding: read each source as UTF-8 and skip a leading UTF-8 byte order mark, as MSBuild
  and GitHub's renderer do. Report a source that is not valid UTF-8 instead of reading it.
  MSBuild reads a project file with a UTF-16 or UTF-32 byte order mark, which no UTF-8
  reading would find references in. Without a byte order mark, MSBuild reads a project file
  as UTF-8 too, but a Markdown file in another encoding that happens to be valid UTF-8,
  such as ASCII text in UTF-16, is read as UTF-8 and can yield no references.
- Report file and line for each missing/nonportable/unowned/unsupported target and the file
  of each unread source, and exit unsuccessfully. Each diagnostic is one line: control,
  format and line-separator characters, a leading whitespace character or colon, and the
  second `#` of each `##[` are written as `\u{hex}` escapes, so a file name or target cannot
  add lines to a diagnostic or make it a GitHub Actions workflow command. Each line that Git
  writes to standard error while listing files, such as a warning that an ignore file is
  unreadable, is reported the same way after `git ls-files:` and fails the check, because the
  listing decides which paths are owned. Git names paths in these lines unquoted, so a path
  with a line ending spans two diagnostics.

This is an existence check for the supported syntax, not a Markdown renderer or MSBuild
interpreter. It does not validate heading anchors, external URLs, HTML links, autolinks,
indented code blocks or arbitrary nested Markdown constructs. MSBuild properties, item
expressions, metadata and globs are counted as skipped; conditions and imports are not
executed. Native restore/build and package README adoption remain separate checks. Historical
Git links are verified against local objects when introduced, not fetched during each check.

The Markdown pass blanks fences and code spans line by line, then removes HTML comments
across the whole file; it does not parse inline content left to right as CommonMark does.
In these accepted cases a link that renders live is not checked, or is checked under the
wrong target, so a broken link can pass. Review link changes in these forms by reading them:

- A `<!--` hides everything up to the next `-->` in the file, even when the opener is
  escaped (`\<!--`) or the closer is in a later paragraph.
- A `-->` inside a code span does not close a comment, although CommonMark closes an inline
  comment there: in ``text <!-- `-->` [x](missing.md) -->`` the link is live.
- Comment syntax inside a destination is removed, so `[x](ok.md<!--c-->)` and
  `[x](ok.md<!-->)` are checked as `ok.md`.
- Code spans pair only within one line. When a span crosses a line ending, its closing
  backtick can pair with a later backtick on that line and hide the text between them.
- A backtick inside a destination pairs with a later backtick and truncates the target:
  `` [x](miss`ing.md) and `y` `` is checked as `miss`.
- Reference definitions are recognized only at the start of a line, so a definition inside
  a block quote (`> [a]: missing.md`) or a list item is not checked.

One Markdown input takes quadratic time: each unclosed `<!--` rescans the rest of the file,
so 280 KB of them takes about 2 seconds. Current documentation is far smaller. Repeated
`](` or `](<` openers take linear time: scanning resumes after each destination, at the `<`
of an angle-bracket destination that has no link or is reported, or at the start of the
destination's line when the opener skipped a line ending, and the scan of an
angle-bracket destination stops at the next opener's `<`. Project files are blanked in one
pass. Line numbers come from one pass over each file.

Regression tests create disposable Git repositories under the system temporary directory and
exercise both valid consumers and actionable failures, including deletion, untracked docs,
ignored output, linked fixtures and command exit status. They remove their fixtures on exit.

## Commit messages

Commitlint uses `commitlint.config.mjs` and Conventional Commits: a recognized lowercase type,
optional scope and nonempty subject. Subject capitalization and header length are
unrestricted, so both `chore: bump dependencies` and `chore: Bump dependencies` pass, as do
Dependabot titles that name several packages, paths and a group. Body and footer lines keep
`@commitlint/config-conventional`'s 100-character limit, and its other rules remain enabled.
CI and the commit hook use the same configuration; dependency bots receive no validation
bypass.

On a pull request, `Repository checks` lints each commit and the title, both alone and as
the squash subject `<title> (#<number>)`. The repository's squash default uses the title as
the subject on `main` when the PR has more than one commit. The title is read from the event
that started the run, and a re-run reuses that event. Editing a ready PR therefore starts a
new run of the whole workflow (the `edited` event), which cancels the run in progress; this
also applies to body and base-branch edits, and to Release Please, which both pushes to and
edits its PR on a refresh. Edits of a closed PR run no jobs. As on a draft, their skipped gate
never reports under the required name, because branch protection counts a skipped job under
that name as passing. GitHub shows a skipped job's `name` expression unevaluated; evaluated,
it would read `Repository integrity (deferred)`. A `main` push lints its last commit,
which is the only check of a subject edited in the merge dialog.
[`pull-request-title.test.ts`](pull-request-title.test.ts) runs the workflow step against
accepted and rejected titles and requires the `edited` trigger.

## Nx task graph and test selection

The root [Nx configuration](../../nx.json) pins the first-party `@nx/dotnet` plugin
through the root [manifest](../../package.json) and lockfile. MSBuild infers project
references, build dependencies and each test project's `test` target. The
[repository tooling](project.json) exposes only its `check` script to Nx, so no npm `test`
script joins the .NET suites.

Install and restore before using the inferred graph:

```bash
npm ci --ignore-scripts
dotnet restore Gloaming.slnx
npm run nx -- show projects -t test
npm run graph
npm run test:affected -- --base=origin/main
npm run nx -- run repository-tools:check
```

Suites are selected by project name: Fast `*.Tests`, Library `*.IntegrationTests` and
Wholesale `*.SystemTests` (see the [test guide](../../tests/README.md#suites)). Nx selects
affected work by task: a test runs when one of its inputs, or an input of a task it depends
on, changed. Local affected commands include staged and unstaged changes when `--head` is
omitted; CI supplies explicit comparison SHAs. Preview a change with
`npm run nx -- show projects --affected -t test --files=<path>`; without `-t`, Nx reports
projects that own or depend on the file rather than affected tasks.

Test inputs are deliberately narrow:

- `default` is the project's own files plus the files `@nx/dotnet` reports from MSBuild
  evaluation: imported props/targets, central package versions, `global.json` and
  `.editorconfig`. Shared test code, such as `tests/Support/PostgreSql`, is an ordinary
  referenced project, so its changes reach consumers through the build graph.
- [`src/Version.props`](../../src/Version.props) is excluded, so the version-only commit
  after a release merge selects no tests.
- The plugin does not report files a project reads from outside its root. Such projects
  declare them in their `project.json`, such as the project declarations Architecture.Tests
  reads and the Wholesale AppHost inputs of the system tests. Projects do not link files
  from other projects; a data fixture belongs to one project and reaches its consumers as
  that project's copied content.

Tests always execute freshly (`cache: false`); inferred build outputs may be reused from
the local `.nx` cache. Nx runs up to two tasks concurrently by default; CI runs three.
Nx Cloud connections are disabled and no remote cache or distributed execution is configured.

[Validate pull requests and main](../../.github/workflows/ci.yml) compares a PR with its base
SHA and a `main` push with the last successful `main` push of that workflow, so a failed or
cancelled run does not drop pending changes. Without a usable base it runs every Fast and
Library test. See the [development guide](../../docs/development.md#build) for the workflows
and the [test guide](../../tests/README.md#reports) for report locations.
