// Release notes are built from these messages: a breaking entry is one line that says what a
// consumer changes. Rules: docs/conventions/repository.md#commit-messages.
export default {
  extends: ["@commitlint/config-conventional"],
  rules: {
    // Capitalization does not change the meaning of a conventional commit.
    "subject-case": [0],
    // Dependency-update titles name packages, paths and groups, and the squash subject appends
    // the PR number; a length limit would only block them.
    "header-max-length": [0],
    "breaking-note-one-paragraph": [2, "always"],
  },
  plugins: [
    {
      rules: {
        // Release Please prints one entry per commit: it joins the wrapped lines of a note, keeps
        // a `-` or `*` list line or a `####` heading as a further line and loses text at a blank
        // line, an indented line or a second footer. The action in CI parses with an older
        // commitlint, which keeps the trailers in a note and starts one at any line that begins
        // with the words, so a note counts only when `BREAKING CHANGE:` starts its line.
        "breaking-note-one-paragraph": ({ raw, notes }) => {
          const marked = raw
            .split(/^BREAKING[ -]CHANGE:\s*/m)
            .slice(1)
            .map((rest) => rest.split(/\r?\n/)[0]);
          const footers = notes.filter(({ text }) =>
            marked.includes(text.split("\n")[0]),
          );
          const trailers =
            /\n([\w-]+: .*(\n[ \t].*)*|\(cherry picked from .*\))/g;
          return [
            footers.length < 2 &&
              !/^BREAKING[ -]CHANGE:[ \t\r]*$/m.test(raw) &&
              footers.every(({ text }) => {
                const note = text.replace(trailers, "").trim();
                return !/\n(\s|[-*] |#### )/.test(note);
              }),
            "a breaking note is one footer of one paragraph: no blank line, indent, list or heading",
          ];
        },
      },
    },
  ],
};
