// Container images that the repository commands start. Each is written as name:tag@sha256:digest,
// like the Testcontainers images in the tests; Renovate updates both (.github/renovate.json), and
// images.test.ts requires one reference per image name across them.

// The PostgreSQL server that `npm run package` gives the package smoke test.
export const postgres =
  "postgres:18.6@sha256:e3d24f6906d0760bf4da0dae872415391ededefad23fd471c47dc53b0ddf3c42";

// The Markdown link checker that `npm run check` runs.
export const lychee =
  "lycheeverse/lychee:0.24.2@sha256:e2d19e57cf6ab037026f20b8e449a1f30d9d7f81eef4194763aab2eab20bd28d";
