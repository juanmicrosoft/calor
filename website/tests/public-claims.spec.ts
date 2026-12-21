import { expect, test } from '@playwright/test';
import { execFile } from 'node:child_process';
import { readFile } from 'node:fs/promises';
import { promisify } from 'node:util';
import { SITE_VERSION } from '../src/lib/version';
import data from '../public/data/benchmark-results.json';
import agents from '../public/data/agent-benchmark-results.json';
import refactoring from '../public/data/agent-refactoring-results.json';
import provenance from '../public/data/benchmark-provenance.json';
import featureSupport from '../public/data/feature-support.json';
import { expandSupportLevels, supportLevelName } from '../src/lib/feature-support';

const metricPages = ['comprehension', 'correctness', 'edit-precision', 'error-detection',
  'generation-accuracy', 'information-density', 'refactoring-stability', 'token-economics'];
const verificationPages = ['philosophy/static-verification', 'syntax-reference/contracts',
  'cli/compile', 'cli/verify', 'benchmarking/metrics/contract-verification'];
const currentRelease = '0.35.0';
const releaseDate = '2026-12-22';
// 0.24.0 carries the 0.21.0 false-proof advisory; its section must keep it.
const advisoryRelease = '0.24.0';
// The release that last published static benchmark numbers. 0.24.0 through 0.35.0 publish none:
// benchmark publication is governed separately (#1276/#1422), through its own benchmark.yml dispatch.
const benchmarkRelease = '0.22.0';
const benchmarkReleaseDate = '2026-09-15';
const pauseHandoff = 'https://github.com/juanmicrosoft/calor/issues/1254#issuecomment-5637070487';
const pauseCheckpoint = 'https://github.com/juanmicrosoft/calor/pull/1438#issuecomment-5637787747';
const ppwDisposition = 'https://github.com/juanmicrosoft/calor/blob/main/docs/plans/0.31-ppw-rows-disposition.md';
const execFileAsync = promisify(execFile);
const calorParseCount = data.programs.filter(program => program.calorSuccess).length;
const cSharpParseCount = data.programs.filter(program => program.cSharpSuccess).length;

test('first-run guide copies the exact workflow run by CI', async ({ page, context }) => {
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  const workflow = await readFile('../.github/workflows/first-run.yml');
  const source = await readFile('content/guides/first-run.mdx', 'utf8');
  expect(source).not.toMatch(/verified/i);
  expect(Buffer.from(source.match(/^```yaml\n([\s\S]*?)^```$/m)![1])).toEqual(workflow);

  await context.grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.route('https://**/*', route => route.abort());
  await page.goto(`${base}/docs/guides/`);
  await page.locator(`article a[href="${base}/docs/guides/first-run/"]`).click();
  const sample = page.getByRole('group', { name: 'YAML code example' });
  await sample.getByRole('button', { name: 'Copy', exact: true }).click();
  await expect(sample.getByRole('button')).toHaveText('Copied');
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(workflow.toString());
});

test('Calor 0.22 nullability guide is discoverable and its internal links and anchors resolve', async ({ page }) => {
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  const guide = '/docs/guides/nullability-and-dotnet-interop/';
  await page.route('https://**/*', route => route.abort());
  for (const path of ['guides', 'syntax-reference/types', 'syntax-reference/binding',
    'syntax-reference/calls', 'guides/verification-guarantees', 'cli/compile',
    'cli/verify', 'philosophy/effects-contracts-enforcement']) {
    await page.goto(`${base}/docs/${path}/`);
    await expect(page.locator(`article a[href^="${base}${guide}"]`).first()).toBeVisible();
    const guideLinks = await page.locator(`article a[href^="${base}${guide}"]`)
      .evaluateAll(elements => elements.map(element => element.getAttribute('href')!));
    for (const link of guideLinks) {
      const response = await page.request.get(link);
      expect(response.status(), link).toBe(200);
      const anchor = link.split('#')[1];
      if (anchor) expect(await response.text(), link).toContain(`id="${anchor}"`);
    }
  }
  await page.goto(`${base}${guide}`);
  const article = page.locator('article');
  // Preserve the original claims; only their documented native spellings changed.
  const nativeClaims = new Map([
    ["Calor 0.22's bounded receiving-boundary checks",
      'the receiving-boundary checks were introduced in Calor 0.22'],
    ['?[str]', 'string[]?'],
    ['[?str]', 'string?[]'],
    ['List<?str>', 'List<string?>'],
    ['?Widget', 'Widget?'],
  ]);
  for (const text of ['Calor0272', 'Calor0273', 'Calor0274', 'Oblivious',
    'constructor inputs', 'not whole-program null safety', 'D3', 'D12', 'D14',
    "Calor 0.22's bounded receiving-boundary checks", '?[str]', '[?str]', 'List<?str>', '?Widget',
    'Mutable assignment/rebinding and constructor inputs',
    "Generic payload checks do not enforce the generic container's own nullability",
    'Array-element checks do not prove that every element',
    'An early return after a null test does not currently narrow a later method argument',
    'This is a manual migration, not an automatic converter rewrite',
    'remains open']) {
    await expect(article).toContainText(nativeClaims.get(text) ?? text);
  }
  const sidebar = page.getByRole('navigation', { name: 'Documentation', exact: true });
  await expect(sidebar.getByRole('link', { name: 'Nullability and .NET Interop', exact: true }))
    .toHaveAttribute('aria-current', 'page');
  const links = await article.locator('a[href^="/"]').evaluateAll(elements =>
    [...new Set(elements.map(element => element.getAttribute('href')!))]);
  for (const link of links) {
    const response = await page.request.get(link);
    expect(response.status(), link).toBe(200);
    const anchor = link.split('#')[1];
    if (anchor) expect(await response.text(), link).toContain(`id="${anchor}"`);
  }
});

test('current converter guides do not describe published releases as pending', async () => {
  for (const document of ['guides/adding-calor-to-existing-projects', 'guides/csharp-interoperability',
    'cli/self-check', 'cli/feature-check', 'cli/convert']) {
    const source = (await readFile(`content/${document}.mdx`, 'utf8')).replace(/\s+/g, ' ');
    expect(source, document).not.toMatch(/unreleased|not (?:yet )?released(?: yet)?|0\.24, the latest release/i);
  }
});

test('C# interoperability guide is discoverable, development-scoped and bounded', async ({ page }) => {
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  const guide = '/docs/guides/csharp-interoperability/';
  await page.route('https://**/*', route => route.abort());
  for (const path of ['guides', 'guides/adding-calor-to-existing-projects', 'cli/convert', 'cli/mcp',
    'cli/migrate', 'cli/feature-check', 'cli/structured-output', 'syntax-reference/calls']) {
    await page.goto(`${base}/docs/${path}/`);
    await expect(page.locator(`article a[href^="${base}${guide}"]`).first()).toBeVisible();
  }
  await page.goto(`${base}${guide}`);
  const article = page.locator('article');
  // Historical comparisons must not imply that earlier releases are still pending.
  for (const text of ['converter support introduced in 0.25', '0.25 and 0.24 are earlier releases',
    'Changed since 0.24', 'Preserved C# is a migration boundary',
    'ref returns (block or', 'reports Partial', 'rescueUnusableMembers: true',
    'passthroughOnError: true', 'conversionPaths.outcome', 'In the tested cases']) {
    await expect(article).toContainText(text);
  }
  await expect(article).not.toContainText('not released yet');
  await expect(article).not.toContainText(/independently (reviewed|verified)/i);
  await expect(article).not.toContainText(/0\.24,\s+the\s+latest release/);
  const links = await article.locator('a[href^="/"]').evaluateAll(elements =>
    [...new Set(elements.map(element => element.getAttribute('href')!))]);
  for (const link of links) {
    const response = await page.request.get(link);
    expect(response.status(), link).toBe(200);
    const anchor = link.split('#')[1];
    if (anchor) expect(await response.text(), link).toContain(`id="${anchor}"`);
  }
  await page.goto(`${base}/docs/cli/feature-check/`);
  await expect(page.locator('article')).toContainText('Known gaps between the registry and 0.25 behavior');
});

// #1664: the search index shows what a page renders: a tag in prose becomes its level, and a tag in
// fenced code or a code span (any fence or backtick run) stays as written.
test('search index expansion renders tags in prose and leaves code as written', () => {
  const tag = '<SupportLevel feature="record" />';
  const level = supportLevelName('record');
  const cases: [string, string][] = [
    [`a ${tag} b`, `a ${level} b`],
    ['```\n' + tag + '\n```\nx ' + tag, '```\n' + tag + '\n```\nx ' + level],
    ['~~~\n' + tag + '\n~~~', '~~~\n' + tag + '\n~~~'],
    ['  ```\n  ' + tag + '\n  ```', '  ```\n  ' + tag + '\n  ```'],
    ['`` ' + tag + ' `` and ' + tag, '`` ' + tag + ' `` and ' + level],
    ['`' + tag + '`', '`' + tag + '`'],
    ['text\n\n    ' + tag + '\n', 'text\n\n    ' + tag + '\n'],
    ['<SupportLevel feature="not-a-feature" />', '<SupportLevel feature="not-a-feature" />'],
    ['<SupportLevel feature="out-var" form="warning" />', "[out-var] Feature 'out-var' is partially supported…"],
  ];
  for (const [input, expected] of cases) expect(expandSupportLevels(input), input).toBe(expected);
});

// #1664: pages state converter support levels only through <SupportLevel>, which renders the level
// from public/data/feature-support.json (the output of `calor feature-check --list`).
test('support levels render from the FeatureSupport registry export', async ({ page }) => {
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  const names: Record<string, string> = { full: 'Full', partial: 'Partial', notsupported: 'NotSupported', manualrequired: 'ManualRequired' };
  // ConversionContext's warning text per level; Full has none.
  const warnings: Record<string, string> = { partial: 'is partially supported', notsupported: 'is not supported',
    manualrequired: 'requires manual intervention' };
  const registry = new Map<string, string>();
  for (const [level, features] of Object.entries(featureSupport.data.features))
    for (const feature of features as { name: string }[]) registry.set(feature.name, level);
  await page.route('https://**/*', route => route.abort());
  for (const [path, count] of [['cli/feature-check', 19], ['cli/convert', 1], ['guides/csharp-interoperability', 1],
    ['syntax-reference/string-operations', 1]] as const) {
    await page.goto(`${base}/docs/${path}/`);
    const rendered = await page.locator('article [data-support-level]').evaluateAll(elements => elements.map(element =>
      ({ feature: element.getAttribute('data-feature')!, level: element.getAttribute('data-support-level')!,
        tag: element.tagName, text: element.textContent ?? '' })));
    expect(rendered.length, path).toBe(count);
    for (const { feature, level, tag, text } of rendered) {
      expect(level, `${path}: ${feature}`).toBe(registry.get(feature));
      if (tag === 'CODE') expect(text, `${path}: ${feature}`).toBe(`[${feature}] Feature '${feature}' ${warnings[level]}…`);
      else expect(text, `${path}: ${feature}`).toBe(names[level]);
    }
  }
  await page.goto(`${base}/docs/guides/csharp-interoperability/`);
  await expect(page.locator('article')).toContainText(`reports ${names[registry.get('string-interpolation')!]}`);
});

test('nullability correction distinguishes binder diagnostics from CLI rejection and preserves history', async ({ page }) => {
  const root = await readFile('../CHANGELOG.md', 'utf8');
  const website = await readFile('content/changelog.mdx', 'utf8');
  for (const source of [root, website]) {
    expect(source).toContain('Correction - 2026-09-11: nullability diagnostics are not CLI enforcement');
    for (const version of ['0.14.0', '0.14.1', '0.14.2']) {
      const section = source.split(`## [${version}]`)[1]?.split('\n## [')[0] ?? '';
      expect(section).toContain('Correction (2026-09-11)');
      expect(section).toMatch(/[Oo]riginal text follows/);
    }
    expect(source).toContain('legacy');
    expect(source).toContain('D3/D12/D14 safeguards');
    const previousRelease = source.split('## [0.21.0]')[1]?.split('\n## [')[0] ?? '';
    expect(previousRelease).toContain('remain analysis-only binder findings');
    expect(previousRelease).toContain('unfinished 0.22 work');
  }
  await page.route('https://**/*', route => route.abort());
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  await page.goto(`${base}/docs/changelog/`);
  await expect(page.locator('article')).toContainText('Other compiler passes may independently reject the same program');
  await page.getByRole('link', { name: 'source and release ancestry', exact: true }).click();
  await expect(page.getByRole('heading', {
    name: 'Diagnostic routing correction (2026-09-11)', exact: true,
  })).toBeInViewport();
  const article = page.locator('article');
  for (const text of ['BindingDiagnosticPolicy', 'Calor0272', 'Calor0273', 'Calor0274',
    'Historical routing through Calor 0.21', 'editor diagnostics could differ',
    'now activate production Errors', 'not the current routing policy for those shapes',
    'D3/D12/D14 safeguards',
    'not a shipped mode', 'changing the declaration to']) {
    await expect(article).toContainText(text);
  }
  await expect(article).not.toContainText('Unreleased (next release)');
  await expect(page.getByRole('link', { name: "Calor 0.22's bounded checks (#1082)", exact: true }))
    .toHaveAttribute('href', 'https://github.com/juanmicrosoft/calor/issues/1082');
  for (const link of await article.locator('a[href^="/"]').evaluateAll(elements =>
    [...new Set(elements.map(element => element.getAttribute('href')!))])) {
    expect((await page.request.get(link)).status(), link).toBe(200);
  }
});

test('closed effect-rows attempts and unknown charges stay separate from historical unrun evidence', async ({ page }) => {
  const ledger = JSON.parse(await readFile('../bench/phase0-agent-native/effect-rows-benefit-ledger.json', 'utf8'));
  expect(ledger.epochRun).toBe(false);
  expect(ledger.verdict).toBe('UNDERPOWERED');
  expect(ledger.legA).toBeNull();
  expect(ledger.legB).toBeNull();
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  await page.route('https://**/*', route => route.abort());
  for (const path of ['benchmarking', 'benchmarking/agent-tasks', 'benchmarking/metrics/effect-discipline']) {
    await page.goto(`${base}/docs/${path}/`);
    await page.locator('article a[href$="/docs/benchmarking/results/#redesigned-pp-w-rows-deferred"]').click();
    await expect(page.getByRole('heading', {
      name: 'Redesigned PP-W-rows: closed without a verdict',
    })).toBeInViewport();
    for (const text of ['closed without a verdict', '2026-12-01', '0.18 compiler', 'retired syntax',
      'Calor0006', 'No redesigned pilot trial completed', 'not evidence for or against effect rows',
      'not a null result', '28 valid dry runs', 'two consumed invalid/censored attempts',
      '442 untouched scheduled identities', 'single total experiment ceiling is USD1,000',
      'USD25.52 each', 'USD51.04 total', 'not measured spend or reconciled charges',
      'unknown', 'not been applied', 'There is no permission to resume',
      'Earlier decision, 2026-09-10', 'superseded ceiling', 'earlier pre-execution hold',
      'negative or null results', 'UNADJUDICATED', 'administrative stop']) {
      await expect(page.locator('article')).toContainText(text);
    }
    await expect(page.locator('article')).toContainText('Local buildability passed on 2026-09-10');
    await expect(page.locator('article')).toContainText('not an agent observation');
    await expect(page.locator('article')).toContainText('Neither the pilot nor confirmation has completed');
    await expect(page.locator('article')).not.toContainText('No redesigned agent collection or benefit result exists');
    await expect(page.locator('article')).not.toContainText('No candidate has established');
    await expect(page.locator('article')).not.toContainText('There is no new sample size, budget');
    await expect(page.getByRole('link', { name: 'reviewed gate closure', exact: true }))
      .toHaveAttribute('href', 'https://github.com/juanmicrosoft/calor/pull/1348');
    await expect(page.getByRole('link', { name: 'historical authorization receipt', exact: true }))
      .toHaveAttribute('href', 'https://github.com/juanmicrosoft/calor/pull/1387');
    await expect(page.getByRole('link', { name: 'central pause handoff', exact: true }))
      .toHaveAttribute('href', pauseHandoff);
    await expect(page.getByRole('link', { name: 'inactive draft checkpoint', exact: true }))
      .toHaveAttribute('href', pauseCheckpoint);
    await expect(page.getByRole('link', { name: 'disposition record', exact: true }))
      .toHaveAttribute('href', ppwDisposition);
    await expect(page.locator('article')).not.toContainText('paused by the user');
    await expect(page.getByRole('link', { name: 'recorded user decision', exact: true }))
      .toHaveAttribute('href', 'https://github.com/juanmicrosoft/calor/issues/1259#issuecomment-5618103570');
    await expect(page.locator('article')).toContainText('Null means uncollected');
    await expect(page.locator('article')).toContainText('It is not the record of the two consumed redesigned attempts');
    await expect(page.locator('article')).toContainText('two cost-eligible task pairs (12 runs)');
  }
  await page.goto(`${base}/docs/benchmarking/evidence-status/`);
  for (const text of ['Local buildability passed on 2026-09-10', 'not an agent observation',
    'closed without a verdict', 'not a null result', '28 valid dry runs',
    'two consumed invalid/censored attempts', '442 untouched scheduled identities',
    'USD1,000', 'USD51.04 total', 'not been applied', 'There is no permission to resume',
    'UNADJUDICATED', 'administrative stop', 'superseded ceiling', 'earlier pre-execution hold']) {
    await expect(page.locator('article')).toContainText(text);
  }
  await expect(page.getByRole('link', { name: 'disposition record', exact: true }))
    .toHaveAttribute('href', ppwDisposition);
  await expect(page.getByRole('link', { name: 'inactive draft checkpoint', exact: true }))
    .toHaveAttribute('href', pauseCheckpoint);
  await expect(page.getByRole('link', { name: 'reviewed gate closure', exact: true }))
    .toHaveAttribute('href', 'https://github.com/juanmicrosoft/calor/pull/1348');
  await expect(page.getByRole('link', { name: 'historical authorization receipt', exact: true }))
    .toHaveAttribute('href', 'https://github.com/juanmicrosoft/calor/pull/1387');
  await expect(page.getByRole('link', { name: 'central pause handoff', exact: true }))
    .toHaveAttribute('href', pauseHandoff);
  await page.goto(`${base}/docs/benchmarking/results/#redesigned-pp-w-rows-approved-pilot-budget-collection-on-hold`);
  await expect(page.getByRole('heading', {
    name: 'Redesigned PP-W-rows: closed without a verdict',
  })).toBeInViewport();
});

test('effect-rows methodology separates registration, tooling, observations and approval', async ({ page }) => {
  const source = await readFile('content/benchmarking/effect-rows-study.mdx', 'utf8');
  expect(source).toContain('16880d006db760d7b47d829fd4282b033c3158a0');
  for (const rule of ['R1', 'R2', 'R3', 'R4', 'R5', 'R6', 'R7', 'R8']) {
    expect(source).toContain(`| ${rule} |`);
  }
  await page.route('https://**/*', route => route.abort());
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  for (const path of ['benchmarking', 'benchmarking/methodology', 'benchmarking/metrics/effect-discipline']) {
    await page.goto(`${base}/docs/${path}/`);
    await page.locator('article a[href$="/docs/benchmarking/effect-rows-study/"]').first().click();
    await expect(page).toHaveURL(/\/effect-rows-study\/$/);
    for (const text of ['UNADJUDICATED', 'administrative stop', 'closed without a verdict',
      '0.18 compiler', 'Calor0006', 'not evidence for or against effect rows', 'not a null result',
      '28 valid dry runs', 'below 50%', 'UNDERPOWERED-CARRIED', 'Tooling is not collection evidence',
      'Local buildability passed on 2026-09-10', 'not an agent observation',
      'two consumed invalid/censored attempts', '442 untouched scheduled identities',
      'USD1,000', 'USD51.04', 'Actual charges are unknown',
      'permanent-retention exception has not been applied', 'no permission to resume',
      'superseded ceiling', 'earlier pre-execution hold']) {
      await expect(page.locator('article')).toContainText(text);
    }
    await expect(page.getByRole('link', { name: 'reviewed gate closure', exact: true }))
      .toHaveAttribute('href', 'https://github.com/juanmicrosoft/calor/pull/1348');
    await expect(page.getByRole('link', { name: 'historical authorization receipt', exact: true }))
      .toHaveAttribute('href', 'https://github.com/juanmicrosoft/calor/pull/1387');
    await expect(page.getByRole('link', { name: 'central pause handoff', exact: true }))
      .toHaveAttribute('href', pauseHandoff);
    await expect(page.getByRole('link', { name: 'disposition record', exact: true }))
      .toHaveAttribute('href', ppwDisposition);
    await expect(page.locator('article')).not.toContainText('paused by the user');
    await expect(page.locator('article')).not.toContainText('No redesigned agent collection or benefit result exists');
  }
});

for (const width of [1366, 390]) {
  test(`product release header and notes stay separate from unfinished research at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 844 });
    await page.route('https://**/*', route => route.abort());
    const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
    await page.goto(`${base}/`);
    const pill = page.locator('header').getByText(`v${currentRelease}`, { exact: true });
    await expect(pill).toHaveAttribute('title', `Docs describe compiler v${currentRelease}`);
    if (width >= 640) await expect(pill).toBeVisible();
    await expect(page.getByText(
      'Check contracts in strict mode and write loop invariants.',
      { exact: true },
    )).toBeVisible();
    await page.getByRole('link', { name: "See what's new", exact: true }).click();
    await expect(page).toHaveURL(/\/docs\/changelog\/$/);
    await expect(page.getByRole('heading', { name: `[${currentRelease}] - ${releaseDate}`, exact: true })).toBeVisible();
    const article = page.locator('article');
    for (const text of ['Advisory: false proofs in 0.21.0 (and the unpublished 0.22.0)',
      '7 false proofs in 4 areas',
      'The published 0.21.0 package is not changed',
      'not a proof that the verifier is sound',
      'Whole-compiler soundness is not established',
      'No independent party adjudicated or verified it',
      'This release publishes no new benchmark results',
      'recorded maintainer override, not a gated release',
      'MILESTONE-FAILED',
      'never reached NuGet',
      'frozen with the release candidate on 2026-10-20, before the 0.25 acceptance',
      'The candidate was re-frozen once',
      'does not measure',
      'No family was ready',
      'Independence is reduced',
      'at most bounded']) {
      await expect(article).toContainText(text);
    }
  });
}

test('agent-first workflow keeps manual reference and bounded provider guidance', async ({ page }) => {
  await page.route('https://**/*', route => route.abort());
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  await page.goto(`${base}/docs/getting-started/how-it-works/`);
  const article = page.locator('article');
  await expect(article).toContainText('Your coding agent writes the Calor code');
  await expect(article).toContainText('calor init');
  await expect(article).toContainText('you do not need to create a .calr file yourself');
  await expect(article).toContainText('without an AI account');
  await expect(article).toContainText('not a filesystem sandbox');
  await expect(article).not.toContainText('reliable system, not a hopeful one');
  const links = await article.locator('a[href^="/"]').evaluateAll(elements =>
    [...new Set(elements.map(element => element.getAttribute('href')!))]);
  for (const link of links) {
    const response = await page.request.get(link);
    expect(response.status(), link).toBe(200);
  }
});

const evidenceLedgerPath = 'docs/benchmarking/evidence-ledger.md';

function checkReadmeClaims(readme: string) {
  const text = readme.replace(/\s+/g, ' ');
  expect(text).not.toMatch(/measurable advantages|tradeoff pays off/i);
  expect(text).toContain('do not establish a language, coding-agent productivity, correctness, or safety advantage');
  expect(readme).toMatch(/\[[^\]]+\]\(docs\/benchmarking\/evidence-ledger\.md\)/);
}

async function checkEvidenceRecords(ledger: string) {
  const table = ledger.split(/\r?\n/).filter(line => line.startsWith('|'));
  const cells = (line: string) => line.slice(1, -1).split('|').map(cell => cell.trim());
  const headers = cells(table[0]);
  const recordColumn = headers.indexOf('Record (repository path and lines)');
  expect(recordColumn).toBeGreaterThanOrEqual(0);
  const rows = table.slice(2);
  expect(rows.length).toBeGreaterThan(0);
  for (const row of rows) {
    const fields = cells(row);
    expect(fields, row).toHaveLength(headers.length);
    for (const citation of fields[recordColumn].split('; ')) {
      const match = /^`([\w./-]+):([1-9]\d*)(?:-([1-9]\d*))?`$/.exec(citation);
      if (!match) throw new Error(`Invalid record citation: ${citation}`);
      const [, path, start, end = start] = match;
      expect(path.split('/'), citation).not.toContain('..');
      expect(path, citation).not.toMatch(/^\//);
      const source = await readFile(`../${path}`, 'utf8');
      expect(+end, citation).toBeGreaterThanOrEqual(+start);
      expect(+end, citation).toBeLessThanOrEqual(source.trimEnd().split('\n').length);
    }
  }
}

test('README evidence claims link to a ledger with verifiable records', async () => {
  checkReadmeClaims(await readFile('../README.md', 'utf8'));
  await checkEvidenceRecords(await readFile(`../${evidenceLedgerPath}`, 'utf8'));
});

test('evidence guard rejects the old README claims even with the disclaimer and link', async () => {
  const readme = await readFile('../README.md', 'utf8');
  for (const claim of ['Calor shows measurable advantages in AI agent comprehension, error detection, edit precision, and refactoring stability.',
    'This tradeoff pays off when:']) {
    expect(() => checkReadmeClaims(`${readme}\n${claim}`)).toThrow();
  }
});

test('evidence guard rejects a missing source even beside a valid citation', async () => {
  const broken = [
    '| Result | Record (repository path and lines) |',
    '|---|---|',
    '| Example | `README.md:1`; `docs/benchmarking/missing-record.md:1` |',
  ].join('\n');
  await expect(checkEvidenceRecords(broken)).rejects.toThrow(/ENOENT.*missing-record\.md/);
});

test('current version and explicitly historical result provenance cannot silently drift', async () => {
  await expect(readFile('public/data/dashboard.html', 'utf8')).rejects.toThrow();
  await expect(readFile('public/data/dashboard.json', 'utf8')).rejects.toThrow();
  const generatedResults = await readFile('../docs/benchmarking/results.md', 'utf8');
  expect(generatedResults).toContain('Generated from website/public/data/benchmark-results.json');
  expect(generatedResults).toContain(`${data.timestamp.slice(0, 10)} from source \`${data.commit}\``);
  expect(generatedResults).toContain(`${data.summary.statisticalRunCount} repetitions`);
  expect(generatedResults).toContain(
    `**Legacy composite direction-normalized ratio:** ${data.summary.overallAdvantage.toFixed(2)}x`,
  );
  expect(generatedResults).toContain(`Calor parser accepted: ${calorParseCount}`);
  expect(generatedResults).toContain(`Roslyn syntax parser accepted: ${cSharpParseCount}`);
  expect(generatedResults).toContain('Lower-is-better metrics invert their raw score ratio');
  expect(generatedResults).toContain('source pairs are not all behaviorally equivalent');
  expect(generatedResults).toContain('not independent program samples');
  expect(generatedResults.replace(/\s+/g, ' ')).toContain(
    'do not establish a language, coding-agent productivity, correctness, or safety advantage',
  );
  expect(generatedResults).toContain('## Metric Ratios');
  expect(generatedResults).not.toContain('## Detailed Results by Benchmark');
  expect(generatedResults).not.toMatch(
    /Overall Advantage|Winner|Where (?:Calor|C#) Wins|AI coding agent effectiveness/,
  );
  const props = await readFile('../Directory.Build.props', 'utf8');
  const fullSourceCommit = (await execFileAsync(
    'git',
    ['rev-parse', provenance.sourceCommit],
    { cwd: '..' },
  )).stdout.trim();
  const sourceProps = (await execFileAsync(
    'git',
    ['show', `${fullSourceCommit}:Directory.Build.props`],
    { cwd: '..' },
  )).stdout;
  expect(SITE_VERSION).toBe(props.match(/<Version>(.*?)<\/Version>/)![1]);
  expect(provenance.sourceCommit).toBe(data.commit);
  expect(provenance.generatedDate).toBe(data.timestamp.slice(0, 10));
  expect(provenance.generatedDate).toBe(benchmarkReleaseDate);
  expect(provenance.publishingRelease).toBe(benchmarkRelease);
  expect(fullSourceCommit).toHaveLength(40);
  expect(sourceProps.match(/<Version>(.*?)<\/Version>/)![1])
    .toBe(provenance.sourceDeclaredVersion);
  expect(provenance.programCount).toBe(data.programs.length);
  expect([...provenance.metricNames].sort()).toEqual(Object.keys(data.metrics).sort());
  expect(provenance.agentTasks.sourceCommit).toBe(agents.commit);
  expect(provenance.agentRefactoring.sourceCommit).toBe(refactoring.commit);
  const installation = await readFile('content/getting-started/installation.mdx', 'utf8');
  expect(installation).not.toContain('Install or update to v0.12.1');
  const results = await readFile('content/benchmarking/results.mdx', 'utf8');
  expect(results).toContain(provenance.sourceCommit);
  expect(results).toContain(provenance.sourceDeclaredVersion);
  expect(results).toContain(data.timestamp.slice(0, 10));
  expect(results).toContain('not all behaviorally equivalent');
  const normalizedResults = results.replace(/\s+/g, ' ');
  expect(normalizedResults).toContain(
    `Calor parser accepted ${calorParseCount} of ${data.programs.length} inputs`,
  );
  expect(normalizedResults).toContain(
    `Roslyn syntax parser accepted ${cSharpParseCount} of ${data.programs.length} C# inputs`,
  );
  for (const path of ['index', 'methodology']) {
    const source = (await readFile(`content/benchmarking/${path}.mdx`, 'utf8')).replace(/\s+/g, ' ');
    expect(source).toContain(provenance.sourceCommit);
    expect(source).toContain(provenance.sourceDeclaredVersion);
    expect(source).toContain(data.timestamp.slice(0, 10));
    expect(source).toContain(`${data.summary.statisticalRunCount} repetitions`);
  }
  for (const path of ['philosophy/index']) {
    const source = await readFile(`content/${path}.mdx`, 'utf8');
    const normalized = source.replace(/\s+/g, ' ');
    const densityClaims = source.split('\n').filter(line =>
      line.includes('Information Density') && /\d+\.\d+x/.test(line));
    expect(densityClaims.length).toBeGreaterThan(0);
    for (const claim of densityClaims) {
      expect(claim).toContain(`${data.metrics.InformationDensity.ratio.toFixed(2)}x`);
    }
    expect(source.replace(/\s+/g, ' ')).toContain('not all behaviorally equivalent');
    expect(normalized).toContain(`prepared for publication with v${benchmarkRelease}`);
    expect(normalized).toContain(`source \`${provenance.sourceCommit}\``);
    expect(normalized).toContain(`declared compiler v${provenance.sourceDeclaredVersion}`);
    expect(normalized).toContain(`${data.summary.statisticalRunCount} repetitions`);
  }
  for (const path of ['methodology', ...metricPages.map(name => `metrics/${name}`)]) {
    const source = await readFile(`content/benchmarking/${path}.mdx`, 'utf8');
    expect(source).not.toMatch(/v0\.12(?:\.1)?\s+(?:dashboard|result|aggregate|ratio|corpus)/i);
    expect(source).toContain('/docs/benchmarking/results/#read-the-results-carefully');
  }
  for (const path of verificationPages) {
    const source = await readFile(`content/${path}.mdx`, 'utf8');
    expect(source).not.toMatch(/always keep|every guard|all other guards remain|always kept/i);
    expect(source).toContain('--contract-mode off');
  }
  // Historical changelog versions remain valid; this check is deliberately scoped.
  expect(await readFile('content/changelog.mdx', 'utf8')).toContain('0.12');
});

test('conceptual pages have distinct purposes, credible examples and canonical limits', async ({ page }) => {
  const pages = ['philosophy/design-principles', 'philosophy/tradeoffs',
    'benchmarking/metrics/effect-discipline', 'guides/verification-guarantees'];
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  await page.route('https://**/*', route => route.abort());
  for (const path of pages) {
    await page.goto(`${base}/docs/${path}/`);
    const article = page.locator('article');
    await expect(article).toContainText('Reader question:');
    const links = await article.locator('a[href^="/"]').evaluateAll(elements =>
      [...new Set(elements.map(element => element.getAttribute('href')!))]);
    for (const link of links) expect((await page.request.get(link)).status(), link).toBe(200);
  }
  const design = await readFile('content/philosophy/design-principles.mdx', 'utf8');
  expect(design).toContain('not every element must have one');
  expect(design).not.toMatch(/Everything Has an ID|without (?:text )?parsing|~16%/);
  const tradeoffs = await readFile('content/philosophy/tradeoffs.mdx', 'utf8');
  expect(tradeoffs).not.toMatch(/Calor Tokens|old_from_balance|Calor wins/);
  const effects = await readFile('content/benchmarking/metrics/effect-discipline.mdx', 'utf8');
  expect(effects.replace(/\s+/g, ' ')).toContain('not an observed tie');
  expect(effects).toContain('not an independent determinism proof');
  expect(effects).not.toMatch(/How Often|Real Bug:/);
});

test('research milestones stay distinct from software releases', async () => {
  const status = await readFile('content/benchmarking/evidence-status.mdx', 'utf8');
  const props = await readFile('../Directory.Build.props', 'utf8');
  const packageJson = JSON.parse(await readFile('package.json', 'utf8')) as { version: string };
  const packageLock = JSON.parse(await readFile('package-lock.json', 'utf8')) as {
    version: string;
    packages: Record<string, { version?: string }>;
  };
  const banner = await readFile('src/components/landing/WhatsNewBanner.tsx', 'utf8');
  const rootChangelog = await readFile('../CHANGELOG.md', 'utf8');
  const websiteChangelog = await readFile('content/changelog.mdx', 'utf8');
  const rootCurrentSection = rootChangelog.match(
    new RegExp(`^## \\[${currentRelease.replaceAll('.', '\\.')}\\][\\s\\S]*?(?=^## \\[)`, 'm'),
  )?.[0] ?? '';
  const normalizedRootCurrentSection = rootCurrentSection.replace(/\s+/g, ' ');
  // Benchmark numbers belong to the release that published them, not to every later release.
  const rootBenchmarkSection = rootChangelog.match(
    new RegExp(`^## \\[${benchmarkRelease.replaceAll('.', '\\.')}\\][\\s\\S]*?(?=^## \\[)`, 'm'),
  )?.[0] ?? '';
  const normalizedRootBenchmarkSection = rootBenchmarkSection.replace(/\s+/g, ' ');
  const websiteCurrentSection = websiteChangelog.match(
    new RegExp(`^## \\[${currentRelease.replaceAll('.', '\\.')}\\][\\s\\S]*?(?=^## \\[)`, 'm'),
  )?.[0] ?? '';
  expect(status).toContain('UNADJUDICATED');
  expect(status).toContain('administrative stop');
  expect(status).toContain('did not itself change `Directory.Build.props`');
  expect(status).toContain('At the M0 closeout, the current compiler remained v0.19.0');
  expect(status).toContain('/docs/changelog/');
  expect(props).toContain(`<Version>${currentRelease}</Version>`);
  expect(SITE_VERSION).toBe(currentRelease);
  expect(packageJson.version).toBe(currentRelease);
  expect(packageLock.version).toBe(currentRelease);
  expect(packageLock.packages[''].version).toBe(currentRelease);
  expect(banner).toContain(`v${currentRelease}`);
  expect(rootChangelog.match(/^## \[([^\]]+)\]/m)?.[1]).toBe('Unreleased');
  expect(rootChangelog.match(/^## \[(\d+\.\d+\.\d+)\]/m)?.[1]).toBe(currentRelease);
  expect(rootCurrentSection).not.toMatch(/Benchmark Results|Statistical: \d+ runs|Overall Advantage/);
  expect(normalizedRootCurrentSection).toContain('This release publishes no new benchmark results');
  expect(normalizedRootCurrentSection).toContain('### Release health');
  expect(normalizedRootCurrentSection).toContain('Silent wrong-output reports since 0.34.0: see the release PR');
  expect(normalizedRootCurrentSection).toContain('Merge-to-publication lag: not measured');
  const previousReleaseSection = rootChangelog.match(
    /^## \[0\.27\.0\][\s\S]*?(?=^## \[)/m,
  )?.[0] ?? '';
  const normalizedPreviousReleaseSection = previousReleaseSection.replace(/\s+/g, ' ');
  expect(normalizedPreviousReleaseSection).toContain('3 calendar days');
  expect(normalizedPreviousReleaseSection).toContain('1 new report (#1677)');
  expect(normalizedPreviousReleaseSection).toContain('not confirmed against the published 0.26.0 package');
  const previousKnownIssueSection = rootChangelog.match(
    /^## \[0\.26\.0\][\s\S]*?(?=^## \[)/m,
  )?.[0] ?? '';
  expect(previousKnownIssueSection.replace(/\s+/g, ' ')).toContain('It is not fixed in 0.26.0');
  const rootAdvisorySection = rootChangelog.match(
    new RegExp(`^## \\[${advisoryRelease.replaceAll('.', '\\.')}\\][\\s\\S]*?(?=^## \\[)`, 'm'),
  )?.[0] ?? '';
  expect(rootAdvisorySection.replace(/\s+/g, ' ')).toContain('7 false proofs in 4 areas');
  expect(websiteCurrentSection).toBe(rootCurrentSection);
  expect(rootBenchmarkSection).toContain('Benchmark Results (Statistical: 30 runs)');
  expect(rootBenchmarkSection).toContain('Programs Tested');
  expect(websiteChangelog.match(/^## \[([^\]]+)\]/m)?.[1]).toBe('Unreleased');
  expect(websiteChangelog.match(/^## \[(\d+\.\d+\.\d+)\]/m)?.[1]).toBe(currentRelease);
  expect(rootBenchmarkSection).toContain(
    `Benchmark Results (Statistical: ${data.summary.statisticalRunCount} runs)`,
  );
  expect(rootBenchmarkSection).toContain(
    `Legacy Composite Direction-Normalized Ratio**: ${data.summary.overallAdvantage.toFixed(2)}`,
  );
  expect(rootBenchmarkSection).toContain(
    `${data.summary.calorWins} category ratios favor Calor; ${data.summary.cSharpWins} favors C#`,
  );
  expect(normalizedRootBenchmarkSection).toContain(
    `Programs Tested**: ${data.summary.programCount}; Calor parser accepted ${calorParseCount}; Roslyn syntax parser accepted ${cSharpParseCount}`,
  );
  expect(rootBenchmarkSection).toMatch(new RegExp(`Recorded [Ss]ource\\*\\*: \`${provenance.sourceCommit}\``));
  expect(rootBenchmarkSection).toContain(`declares version ${provenance.sourceDeclaredVersion}`);
  for (const metric of ['Comprehension', 'ErrorDetection', 'TokenEconomics', 'InformationDensity'] as const) {
    const result = data.metrics[metric];
    expect(normalizedRootBenchmarkSection).toContain(
      `${metric} ${result.ratio.toFixed(2)}x [${result.ci95[0].toFixed(3)}, ${result.ci95[1].toFixed(3)}]`,
    );
  }
  expect(normalizedRootBenchmarkSection).toContain('repeat deterministic observations over a fixed corpus');
  expect(normalizedRootBenchmarkSection).toMatch(/not independent samples|do not establish independent sampling uncertainty/);
  expect(normalizedRootBenchmarkSection).toMatch(/Each metric is direction-normalized so (?:a value|values) above 1 favor(?:s)? Calor/);
  expect(normalizedRootBenchmarkSection).toMatch(/source pairs are not all behaviorally equivalent/i);
  expect(normalizedRootBenchmarkSection.toLowerCase()).toContain(
    'no measured language, agent-productivity, correctness, or safety advantage',
  );
  expect(rootBenchmarkSection).not.toContain('Overall Advantage');
  expect(rootBenchmarkSection).not.toContain('Calor scores higher');
  expect(rootBenchmarkSection).not.toContain('higher calculator score');
  expect(websiteCurrentSection).not.toMatch(/Benchmark Results|Statistical: \d+ runs|Overall Advantage/);
  expect(websiteCurrentSection).not.toContain(
    `${data.summary.overallAdvantage.toFixed(2)}x`,
  );
  expect(websiteCurrentSection).not.toContain(`${data.summary.programCount} programs`);
  expect(websiteCurrentSection).not.toContain(provenance.sourceCommit);
  for (const metric of Object.values(data.metrics)) {
    expect(websiteCurrentSection).not.toContain(`${metric.ratio.toFixed(2)}x`);
  }
  for (const path of ['benchmarking/index', 'benchmarking/results', 'guides/adoption-playbook']) {
    const source = await readFile(`content/${path}.mdx`, 'utf8');
    expect(source).toContain('/docs/benchmarking/evidence-status/');
  }
});

test('adoption guidance separates compiler behavior from workflow evidence', async () => {
  const howItWorks = await readFile('content/getting-started/how-it-works.mdx', 'utf8');
  const adoption = await readFile('content/guides/adoption-playbook.mdx', 'utf8');
  const philosophy = await readFile('content/philosophy/index.mdx', 'utf8');
  const tradeoffs = await readFile('content/philosophy/tradeoffs.mdx', 'utf8');
  const normalizedHow = howItWorks.replace(/\s+/g, ' ');
  const normalizedAdoption = adoption.replace(/\s+/g, ' ');
  const normalizedPhilosophy = philosophy.replace(/\s+/g, ' ');
  const normalizedTradeoffs = tradeoffs.replace(/\s+/g, ' ');
  expect(howItWorks).not.toContain('creates a reliable system, not a hopeful one');
  expect(howItWorks).not.toContain('typically writes Calor correctly');
  expect(howItWorks).not.toContain('automatically retries with the correct');
  expect(howItWorks).not.toContain('AI Models Are Excellent Learners');
  expect(howItWorks).not.toContain('more robust than either alone');
  expect(normalizedHow).toContain('did not test the full feedback loop');
  expect(normalizedHow).toContain('not a model-wide reliability result');
  expect(normalizedHow).toContain('does not guarantee a correct retry');
  expect(normalizedAdoption).toContain('Workflow savings are unmeasured');
  expect(normalizedAdoption).toContain('not established a qualifying adopter');
  expect(normalizedAdoption).toContain('Only a clean, non-vacuous, assumption-free `proven`');
  expect(normalizedPhilosophy).toContain('not established a qualifying adopter, independent adopter handoff');
  expect(normalizedPhilosophy).toContain('economic advantage');
  expect(philosophy).not.toContain('Interoperate seamlessly');
  expect(philosophy).not.toContain('existing CI/CD pipeline works');
  expect(philosophy).not.toContain('reliable AI workflows');
  expect(normalizedTradeoffs).toContain('not evidence that it reduces total cost or defects');
  expect(normalizedTradeoffs).toContain('Whether that improves real editing accuracy remains a workload-dependent hypothesis');
  expect(tradeoffs).not.toContain('tradeoff pays off');
  for (const source of [howItWorks, adoption, philosophy, tradeoffs]) {
    expect(source).toContain('/docs/benchmarking/evidence-status/');
  }
});

test('benchmark methodology distinguishes artifacts, failed runs and proposals', async ({ page }) => {
  const methodology = await readFile('content/benchmarking/methodology.mdx', 'utf8');
  const results = await readFile('content/benchmarking/results.mdx', 'utf8');
  const llm = JSON.parse(await readFile('public/data/llm-results.json', 'utf8')) as {
    timestamp: string;
    provider: string;
    summary: { totalTasks: number; calorCompilationRate: number; cSharpCompilationRate: number };
    results: Array<{ task: { category: string; scoring: {
      compilation: number; testCases: number; contracts: number;
    } } }>;
  };
  const safety = JSON.parse(await readFile('public/data/safety-results.json', 'utf8')) as {
    timestamp: string; provider: string; summary: { totalTasks: number };
  };
  const effectDiscipline = JSON.parse(
    await readFile('public/data/effect-discipline-results.json', 'utf8'),
  ) as { timestamp: string; provider: string; summary: { totalTasks: number } };
  const agentCategoryTotals = Object.values(agents.categories)
    .reduce((totals, category) => ({
      passed: totals.passed + category.passed,
      total: totals.total + category.total,
    }), { passed: 0, total: 0 });
  const normalizedMethodology = methodology.replace(/\s+/g, ' ');
  const normalizedResults = results.replace(/\s+/g, ' ');
  expect(methodology).toContain(provenance.sourceCommit);
  expect(methodology).toContain(provenance.agentTasks.sourceCommit);
  expect(methodology).toContain(provenance.agentRefactoring.sourceCommit);
  expect(methodology).toContain(llm.timestamp.slice(0, 10));
  expect(methodology).toContain(`${llm.summary.totalTasks} tasks`);
  expect(methodology).toContain(`Provider \`${llm.provider}\``);
  expect(llm.summary.calorCompilationRate).toBe(0);
  expect(llm.summary.cSharpCompilationRate).toBe(0);
  expect(normalizedMethodology).toContain('zero valid generations');
  expect(normalizedMethodology).toContain('not interpretable as parity');
  expect(normalizedMethodology).toContain('proposed methodology');
  expect(new Set(llm.results.map(result => result.task.category)))
    .toEqual(new Set(['basic-algorithms', 'contracts', 'data-structures', 'logic']));
  expect(llm.results.filter(result => result.task.scoring.contracts === 0.2)).toHaveLength(40);
  expect(llm.results.filter(result => result.task.scoring.contracts === 0.3)).toHaveLength(10);
  expect(Object.keys(agents.categories)).toHaveLength(18);
  expect(agentCategoryTotals).toEqual({ passed: 78, total: 89 });
  expect(agents.summary.passed).toBe(77);
  expect(methodology).not.toContain('measure real-world effectiveness');
  expect(methodology).not.toContain('explain why Calor achieves its overall advantage');
  expect(normalizedResults).toContain('largest affordable design was three runs per cell at **0.48 power**');
  expect(normalizedResults).toContain('does not present `0.868` as affordable power');
  expect(normalizedResults).toContain('Formal M0 status is **UNADJUDICATED**');
  expect(normalizedResults).toContain('protected three-arm adopter comparison');
  await page.route('https://**/*', route => route.abort());
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  await page.goto(`${base}/docs/benchmarking/results/`);
  await page.locator('article a[href$="/docs/benchmarking/methodology/#published-artifact-inventory"]').click();
  await expect(page).toHaveURL(/\/methodology\/#published-artifact-inventory$/);
  await expect(page.getByRole('heading', { name: 'Published artifact inventory' })).toBeInViewport();
  const rows = page.getByRole('row');
  const inventory = [
    {
      label: 'Eight-metric static dashboard',
      text: [data.timestamp.slice(0, 10), '217 source pairs', 'legacy 1.32x composite'],
      href: `https://github.com/juanmicrosoft/calor/commit/${provenance.sourceCommit}`,
    },
    {
      label: 'Correctness estimation mode',
      text: ['217 source pairs', 'Historical heuristic scoring', 'one of the eight'],
      href: `${base}/docs/benchmarking/metrics/correctness/`,
    },
    {
      label: 'Historical Safety estimation',
      text: ['2026-02-17', 'e02684e1', '59799d1', '40 programs',
        'historical 1.59x Safety headline'],
      href: 'https://github.com/juanmicrosoft/calor/blob/e02684e132cd86044ece331bf4c34a9eaaf0e8d6/website/public/data/benchmark-results.json',
    },
    {
      label: 'Historical Effect Discipline estimation',
      text: ['2026-02-17', 'e02684e1', '59799d1', '40 programs',
        'historical 1.00x tie'],
      href: 'https://github.com/juanmicrosoft/calor/blob/e02684e132cd86044ece331bf4c34a9eaaf0e8d6/website/public/data/benchmark-results.json',
    },
    {
      label: 'Checked-in 50-task LLM artifact',
      text: ['2026-02-21', '50 tasks', 'zero valid generations', 'not a parity result'],
      href: 'https://github.com/juanmicrosoft/calor/blob/c89938c9d19fdb53daa1eabde90b438074508fa1/website/public/data/llm-results.json',
    },
    {
      label: 'Safety provider artifact',
      text: [safety.timestamp.slice(0, 10), `${safety.summary.totalTasks} tasks`,
        `Provider ${safety.provider}`, 'All 60 calls', 'Does not support'],
      href: 'https://github.com/juanmicrosoft/calor/blob/c89938c9d19fdb53daa1eabde90b438074508fa1/website/public/data/safety-results.json',
    },
    {
      label: 'Effect Discipline provider artifact',
      text: [effectDiscipline.timestamp.slice(0, 10),
        `${effectDiscipline.summary.totalTasks} tasks`, `Provider ${effectDiscipline.provider}`,
        'All 80 calls', 'Does not contribute'],
      href: 'https://github.com/juanmicrosoft/calor/blob/c89938c9d19fdb53daa1eabde90b438074508fa1/website/public/data/effect-discipline-results.json',
    },
    {
      label: 'Agent task snapshot',
      text: ['2026-02-16', '89 tasks', '17 categories', '18 category entries',
        '77/89', '78/89', '86.5%', '87.6%'],
      href: 'https://github.com/juanmicrosoft/calor/commit/107462e',
    },
    {
      label: 'Agent refactoring snapshot',
      text: ['2026-02-15', '20 tasks per language', 'three runs per task', '95%'],
      href: 'https://github.com/juanmicrosoft/calor/commit/580e189',
    },
    {
      label: 'PP-E1 effect-row proof point',
      text: ['2026-08-27', '10 seeded mutations plus 40 ordinary-task runs',
        'claude-opus-4-8', 'Claude Code 2.1.243', 'v0.14.3 control',
        'v0.15.0 treatment', 'HIT'],
      href: 'https://github.com/juanmicrosoft/calor/blob/3bb2601e3ff83597ddf2f27dcc334b6399ab97ea/bench/phase0-agent-native/effect-rows-probe-ledger.json',
    },
    {
      label: 'PP-W-rows practice and sizing',
      text: ['2026-09-01', '28 valid practice runs', 'zero runs', 'claude-opus-4-8',
        'Claude Code 2.1.248 and 2.1.252', 'pre-rows/permissive control',
        'strict treatment', 'does not resolve', '283ec9f9964ddd5b21da15b646a0dd77d53de99e',
        '3bb2601e3ff83597ddf2f27dcc334b6399ab97ea', 'UNDERPOWERED'],
      href: 'https://github.com/juanmicrosoft/calor/blob/82a7c653cbf1ea2f6231e38cc328c74a34e6589b/bench/phase0-agent-native/effect-rows-benefit-ledger.json',
    },
    {
      label: 'Redesigned PP-W-rows protocol',
      text: ['2026-09-08', 'Registered method, not collected observations', 'Local buildability subsequently passed',
        '2026-09-10', 'No agent-benefit result', 'later attempts are tracked separately'],
      href: 'https://github.com/juanmicrosoft/calor/blob/16880d006db760d7b47d829fd4282b033c3158a0/docs/plans/2026-09-05-ppw-rows-fixture-redesign.md',
    },
    {
      label: 'Closed redesigned PP-W-rows study',
      text: ['2026-09-11', 'closed without a verdict on 2026-12-01', '0.18 compiler and retired syntax',
        'Two consumed invalid/censored attempts', '442 untouched identities out of 444',
        'USD1,000 total ceiling', 'USD51.04 total', 'actual charges are unknown',
        'not measured spend', 'exception not applied', 'No permission to resume',
        'Neither pilot nor confirmation completed', 'no benefit or null result',
        'not evidence for or against effect rows'],
      href: pauseHandoff,
    },
  ];
  for (const item of inventory) {
    const row = rows.filter({ hasText: item.label });
    await expect(row).toHaveCount(1);
    for (const text of item.text) {
      await expect(row).toContainText(text);
    }
    await expect(row.locator(`a[href="${item.href}"]`)).toHaveCount(1);
  }
  const closedRow = rows.filter({ hasText: 'Closed redesigned PP-W-rows study' });
  await expect(closedRow.locator(`a[href="${ppwDisposition}"]`)).toHaveCount(1);
});

test('agent task snapshot keeps provenance, verifier levels and interpretation bounded', async ({ page }) => {
  const agentTasks = await readFile('content/benchmarking/agent-tasks.mdx', 'utf8');
  const index = await readFile('content/benchmarking/index.mdx', 'utf8');
  const methodology = await readFile('content/benchmarking/methodology.mdx', 'utf8');
  const dashboard = await readFile('src/components/benchmarks/AgentBenchmarkDashboard.tsx', 'utf8');
  const generator = await readFile('../tests/E2E/agent-tasks/generate-benchmark.sh', 'utf8');
  const categoryTotals = Object.values(agents.categories)
    .reduce((totals, category) => ({
      passed: totals.passed + category.passed,
      total: totals.total + category.total,
    }), { passed: 0, total: 0 });
  expect(agents.timestamp.slice(0, 10)).toBe('2026-02-16');
  expect(agents.summary).toMatchObject({
    totalTasks: 89,
    passed: 77,
    failed: 12,
    passRate: 86.5,
    categoryCount: 17,
    threshold: 80,
  });
  expect(Object.keys(agents.categories)).toHaveLength(18);
  expect(categoryTotals).toEqual({ passed: 78, total: 89 });
  expect(provenance.agentTasks).toMatchObject({
    sourceCommit: agents.commit,
    model: null,
    claudeCodeVersion: null,
    calorInitRan: false,
    transpilationChecks: 89,
    syntaxPatternScripts: 89,
    contractVerificationTasks: 0,
    behavioralExecutionTasks: 0,
  });
  for (const source of [agentTasks, index, methodology]) {
    const normalized = source.replace(/\s+/g, ' ');
    for (const text of ['2026-02-16', '77/89', '17 categories', '18 category',
      '78/89', '80%', 'project-defined']) {
      expect(normalized).toContain(text);
    }
    expect(normalized).toContain('89 tasks');
    expect(normalized).toMatch(/zero (?:enabled )?contract-verdict checks/i);
    expect(normalized).toMatch(/zero (?:enabled )?behavioral executions/i);
    expect(normalized).toContain('independent adopter handoff');
    expect(normalized).toContain('C#/protected-C#/Calor');
    expect(normalized).toMatch(/not (?:a )?(?:current model|calibrated reliability|part of)/i);
    expect(source).not.toMatch(/users can expect|practical reliability|validates? that Claude/i);
  }
  const normalizedPage = agentTasks.replace(/\s+/g, ' ');
  for (const text of ['107462e', 'exact Claude model', 'were not recorded',
    'skipped `calor init`', 'lifecycle hooks', 'Syntax-pattern script',
    'Calor transpilation', 'Contract verdict', 'Behavioral execution',
    '89 of 89 tasks', '0 of 89 tasks', 'produced a `.g.cs` file',
    'generated C# built', 'all 18 entries',
    'not a current model-wide success rate', 'independent adopter handoff',
    'C#/protected-C#/Calor result', '/docs/benchmarking/evidence-status/']) {
    expect(normalizedPage).toContain(text);
  }
  for (const category of Object.values(agents.categories)) {
    expect(agentTasks).toContain(`| ${category.name} | ${category.passed}/${category.total} |`);
  }
  expect(normalizedPage).toContain('not a provenance-preserving refresh path');
  expect(normalizedPage).toContain('fail-closed archival stub');
  expect(agentTasks).not.toContain('./tests/E2E/agent-tasks/generate-benchmark.sh');
  expect(generator).toContain('exit 1');
  expect(generator).toContain('archived and cannot refresh agent-benchmark-results.json');
  expect(generator).not.toContain('OUTPUT_FILE');
  expect(generator).not.toContain('TOTAL_PASS');
  expect(generator).not.toContain('fallback data');
  const artifactBefore = await readFile('public/data/agent-benchmark-results.json', 'utf8');
  let generatorExitCode = 0;
  try {
    await execFileAsync('bash', [
      '../tests/E2E/agent-tasks/generate-benchmark.sh',
      '--output',
      '/tmp/agent-benchmark-results-should-not-exist.json',
    ]);
  } catch (error) {
    generatorExitCode = (error as { code?: number }).code ?? -1;
  }
  expect(generatorExitCode).toBe(1);
  expect(await readFile('public/data/agent-benchmark-results.json', 'utf8')).toBe(artifactBefore);
  expect(dashboard).toContain('provenance.transpilationChecks');
  expect(dashboard).toContain('provenance.syntaxPatternScripts');
  expect(dashboard).toContain('provenance.contractVerificationTasks');
  expect(dashboard).toContain('provenance.behavioralExecutionTasks');
  expect(dashboard).not.toMatch(/users can expect|practical reliability|validates? that Claude/i);

  await page.route('https://**/*', route => route.abort());
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  await page.goto(`${base}/docs/benchmarking/agent-tasks/`);
  const article = page.locator('article');
  await expect(article).toContainText('77/89');
  await expect(article).toContainText('78/89');
  await expect(article).toContainText('17 categories');
  await expect(article).toContainText('18 category entries');
  await expect(article).toContainText('project-defined reporting gate');
  await expect(article).toContainText('not a calibrated production reliability');
  await expect(article).toContainText('Unreconciled artifact totals');
  await expect(article).toContainText('Recorded Summary Rate');
  await expect(article).toContainText('86.5%');
  await expect(article).toContainText('87.6%');
  await expect(article).toContainText('Recorded Summary Categories');
  await expect(article).toContainText('17');
  await expect(article).toContainText('18 entries');
  await expect(article).toContainText('All 89 tasks required Calor-to-C# transpilation');
  await expect(article).toContainText('all 89 used text-pattern scripts');
  await expect(article).toContainText('0 enabled contract-verdict checks');
  await expect(article).toContainText('0 behavioral executions');
  await expect(article).toContainText('generated C# was not built or executed');
});

test('homepage describes benefits without implying that checks prove the whole program', async ({ page }) => {
  await page.route('https://**/*', route => route.abort());
  const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
  await page.goto(`${base}/`);
  const example = page.locator('#discount-example');
  await expect(example).toContainText('Calor0410');
  await expect(example).toContainText("Function 'Discount' uses effect 'cw' but does not declare it");
  await expect(example).toContainText('Only the first keeps the original rule');
  const benefits = page.getByRole('region', { name: 'What this check misses' });
  await expect(benefits).toContainText('a $50 order should get a $5 discount');
  await expect(benefits).toContainText('Static contract verification is opt-in');
  await expect(page.getByRole('main')).toContainText('do not show that Calor makes AI agents more productive');
  await benefits.getByRole('link', { name: 'guide to checks and their limits' }).click();
  await expect(page).toHaveURL(/\/verification-guarantees\/$/);
  const article = page.locator('article');
  for (const text of ['--contract-mode debug', '--contract-mode release', '--contract-mode off',
    '--keep-proven-guards', 'unsupported', 'Parameter mutation and numeric limits', 'NaN',
    'early and nested returns', 'shared postcondition exit', 'Calor1001', 'Calor1004',
    'preserves unknown operands', 'Runtime quantifier limits', 'Calor0326',
    'no silent static-only fallback', 'Contract proofs do not establish effect completeness',
    'including compound assignments, charge mut', 'not universally complete effect checking']) {
    await expect(article).toContainText(text);
  }
  await page.goto(`${base}/docs/benchmarking/results/`);
  const note = page.getByRole('note', { name: 'Benchmark provenance' });
  await expect(note).toContainText(provenance.sourceCommit);
  await expect(note).toContainText(`v${provenance.sourceDeclaredVersion}`);
  await expect(note).toContainText('not an independently attested measurement binary');
  await expect(page.getByRole('heading', { name: 'Static Benchmark Snapshot' })).toBeVisible();
  await expect(note).toContainText('not an agent-productivity measurement');
  await expect(note).toContainText('not all behaviorally equivalent');
  expect(data.metrics.InformationDensity.winner).toBe('csharp');
  expect(data.metrics.InformationDensity.ratio).toBeLessThan(1);
  await expect(page.locator('article')).toContainText('normalized ratio favors C#');
});

for (const width of [1366, 390]) {
  test(`linked current references preserve safety boundaries and attribution at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 844 });
    await page.route('https://**/*', route => route.abort());
    const base = process.env.NEXT_PUBLIC_BASE_PATH || '';
    await page.goto(`${base}/docs/benchmarking/results/`);
    await page.locator('article a[href$="/docs/benchmarking/methodology/"]').click();
    await expect(page).toHaveURL(/\/methodology\/$/);
    await expect(page.locator('article')).toContainText(provenance.sourceCommit);
    await expect(page.locator('article')).toContainText(provenance.sourceDeclaredVersion);
    await expect(page.locator('article')).toContainText('not independently recorded');
    for (const name of metricPages) {
      await page.goto(`${base}/docs/benchmarking/metrics/${name}/`);
      await page.locator('article').getByRole('link', { name: 'snapshot provenance and limits', exact: true }).click();
      await expect(page).toHaveURL(/\/results\/#read-the-results-carefully$/);
      await expect(page.getByRole('heading', { name: 'Read the Results Carefully', exact: true })).toBeInViewport();
      await expect(page.locator('article')).toContainText('normalized ratio favors C#');
    }
    for (const path of verificationPages) {
      await page.goto(`${base}/docs/${path}/`);
      await expect(page.locator('article')).toContainText('--contract-mode off');
      if (path.endsWith('static-verification') || path.endsWith('contract-verification')) {
        await expect(page.locator('article')).toContainText('46341');
        await expect(page.locator('article')).toContainText('2147395600');
        await expect(page.locator('article')).toContainText('OverflowException');
        await expect(page.locator('article')).not.toContainText('-2147479015');
        await expect(page.locator('article')).toContainText('Calor1004');
        if (path.endsWith('static-verification')) {
          await expect(page.locator('article')).toContainText('module overflow policy');
        } else {
          await expect(page.locator('article')).toContainText('not a new measurement of historical benchmarks');
        }
        await page.locator('article').getByRole('link', { name: 'integer overflow policy', exact: true }).click();
        await expect(page).toHaveURL(/\/verification-guarantees\/#integer-overflow-policy$/);
        await expect(page.getByRole('heading', { name: 'Integer overflow policy', exact: true })).toBeInViewport();
        await expect(page.locator('article')).toContainText('overflow=unchecked');
        await expect(page.locator('article')).toContainText('checked-arithmetic');
        await expect(page.locator('article')).toContainText('disables contract checks, not this overflow exception');
      }
    }
  });
}
