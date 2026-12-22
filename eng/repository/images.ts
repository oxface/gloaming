// Container images that the repository commands start. Each is written as name:tag@sha256:digest,
// like the Testcontainers images in the tests; Renovate updates both (.github/renovate.json), and
// images.test.ts requires one reference per image name across them.

// The Markdown link checker that `npm run check` runs.
export const lychee =
  "lycheeverse/lychee:0.24.2@sha256:e2d19e57cf6ab037026f20b8e449a1f30d9d7f81eef4194763aab2eab20bd28d";
