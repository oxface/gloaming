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
  },
};
