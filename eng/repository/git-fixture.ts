// `npm test` imports this module before the test runner starts (`node --import`).
// Git hooks export GIT_DIR, GIT_INDEX_FILE and related variables. Commands that inherit
// them target the repository being committed instead of their working directory, so a
// fixture's init, config, commit or reset would rewrite the developer's repository.
for (const name of Object.keys(process.env)) {
  if (name.startsWith("GIT_")) delete process.env[name];
}
