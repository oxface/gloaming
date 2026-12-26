// Compares the C# example of a README with the region of a program that the build compiles, for the
// check of the root README (readme-example.test.ts).

type Excerpt = { line: number; lines: string[] };

// Each block of a Markdown text that is fenced as C#, under any of the three names of the language,
// with the number of its first line.
const csharpBlocks = (markdown: string) => {
  const blocks: Excerpt[] = [];
  let open: { fence: string; block: Excerpt } | undefined;
  for (const [index, line] of markdown.split(/\r?\n/).entries()) {
    const [, fence, language] = /^\s*(`{3,}|~{3,})\s*(.*)$/.exec(line) ?? [];
    if (open === undefined) {
      if (fence === undefined) continue;
      open = { fence, block: { line: index + 2, lines: [] } };
      if (/^(?:csharp|cs|c#)(?:\s|$)/i.test(language!)) blocks.push(open.block);
    } else if (language === "" && fence!.startsWith(open.fence))
      open = undefined;
    else open.block.lines.push(line);
  }
  return blocks;
};

// Each region of a C# source with this name, with the number of its first line.
const regions = (source: string, name: string) => {
  const lines = source.split(/\r?\n/);
  return lines.flatMap((line, index): Excerpt[] => {
    if (line.trim() !== `#region ${name}`) return [];
    const rest = lines.slice(index + 1);
    const end = rest.findIndex((next) => /^\s*#endregion\b/.test(next));
    return [{ line: index + 2, lines: end < 0 ? rest : rest.slice(0, end) }];
  });
};

// What keeps the only C# block of the README from being the named region of the source: a wrong
// number of either, or the first line that differs.
export const exampleProblems = (
  readme: string,
  source: string,
  region: string,
) => {
  const blocks = csharpBlocks(readme);
  const found = regions(source, region);
  const problems: string[] = [];
  if (blocks.length !== 1)
    problems.push(`the README has ${blocks.length} C# blocks, not one`);
  if (found.length !== 1)
    problems.push(
      `the program has ${found.length} regions named "${region}", not one`,
    );
  if (problems.length > 0) return problems;

  const [shown, compiled] = [blocks[0]!, found[0]!];
  const length = Math.max(shown.lines.length, compiled.lines.length);
  for (let index = 0; index < length; index++)
    if (shown.lines[index] !== compiled.lines[index])
      return [
        `README line ${shown.line + index}: ${shown.lines[index] ?? "(the block has ended)"}`,
        `program line ${compiled.line + index}: ${compiled.lines[index] ?? "(the region has ended)"}`,
      ];
  return [];
};
