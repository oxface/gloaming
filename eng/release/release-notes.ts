export function releaseNotes(changelog: string, version: string): string {
  const sections = changelog.split(/^## /m).slice(1);
  const matches = sections.filter((section) => {
    const heading = section.split("\n", 1)[0]?.trimEnd() ?? "";
    return (
      heading.startsWith(`[${version}](`) ||
      heading === version ||
      heading.startsWith(`${version} `)
    );
  });
  const section = matches[0];
  const notes = section?.slice(section.indexOf("\n") + 1).trim();
  if (matches.length !== 1 || !section?.includes("\n") || !notes) {
    throw new Error(`Expected one nonempty changelog section for ${version}`);
  }
  return notes;
}
