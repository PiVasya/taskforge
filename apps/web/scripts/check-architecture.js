// Structural boundaries only. Behavior belongs in executable tests or real browser checks,
// not in assertions about component markup, private names or CSS values.
const fs = require('fs');
const path = require('path');

const root = path.resolve(__dirname, '..', 'src');

function fail(message) {
  console.error(`Frontend architecture invariant failed: ${message}`);
  process.exit(1);
}

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const fullPath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(fullPath) : [fullPath];
  });
}

function read(relativePath) {
  const fullPath = path.join(root, relativePath);
  if (!fs.existsSync(fullPath)) fail(`missing src/${relativePath}`);
  return fs.readFileSync(fullPath, 'utf8');
}

const requiredFiles = [
  'app/AppShell.jsx',
  'app/PublicShell.jsx',
  'app/AppProviders.jsx',
  'components/shell/PersistentBackground.jsx',
  'components/shell/AppHeader.jsx',
  'components/shell/DesktopSidebar.jsx',
  'components/shell/MobileNavigation.jsx',
  'components/shell/AdminNavigation.jsx',
  'components/shell/PageContent.jsx',
  'contexts/UiSettingsContext.jsx',
  'contexts/QuotaContext.jsx',
  'data/queryClient.js',
  'data/QueryClientProvider.jsx',
  'hooks/useQuery.js',
  'features/assignment-solve/AssignmentSolveFeature.jsx',
  'features/assignment-solve/assignmentSolveSupport.js',
  'features/assignment-solve/imageTaskModel.js',
  'features/assignment-solve/components/AssignmentSolvePresentation.jsx',
  'features/assignment-solve/solveDraftStore.js',
  'features/attempts/attemptAnswerStore.js',
  'features/attempts/AttemptCountdown.jsx',
  'features/task-test/index.js',
  'features/task-test/TaskTestQuestion.jsx',
  'features/task-test/TaskTestSolve.jsx',
  'features/task-test/TaskTestEditor.jsx',
  'features/math-task/index.js',
  'features/math-task/MathTaskBlock.jsx',
  'features/math-task/MathTaskSolve.jsx',
  'features/math-task/MathTaskEditor.jsx',
  'features/settings/SettingsFeature.jsx',
  'features/course-assignments/CourseAssignmentsFeature.jsx',
  'features/course-assignments/courseMapDebug.js',
  'features/assignment-edit/AssignmentEditFeature.jsx',
  'features/admin-solutions/useAdminSolutionsData.js',
];
requiredFiles.forEach(read);

if (fs.existsSync(path.join(root, 'components', 'Layout.jsx'))) {
  fail('legacy page-owned Layout.jsx returned');
}

const sourceFiles = walk(root).filter((file) => /\.(js|jsx)$/.test(file) && !/\.(test|spec)\.(js|jsx)$/.test(file));
const source = sourceFiles.map((file) => [file, fs.readFileSync(file, 'utf8')]);

function importedSpecifiers(text) {
  const result = [];
  const patterns = [
    /\bfrom\s+['"]([^'"]+)['"]/g,
    /\bimport\s*\(\s*['"]([^'"]+)['"]\s*\)/g,
  ];
  for (const pattern of patterns) {
    let match;
    while ((match = pattern.exec(text)) !== null) result.push(match[1]);
  }
  return result;
}

for (const [file, text] of source) {
  const relative = path.relative(root, file);
  if (!relative.startsWith(`features${path.sep}`)) continue;
  for (const specifier of importedSpecifiers(text)) {
    if (!specifier.startsWith('.')) continue;
    const resolved = path.resolve(path.dirname(file), specifier);
    const pagesRoot = path.join(root, 'pages') + path.sep;
    if (resolved.startsWith(pagesRoot)) {
      fail(`feature depends on route layer: src/${relative} -> ${specifier}`);
    }
  }
}

for (const [file, text] of source) {
  const relative = path.relative(root, file);
  if (relative.startsWith(`pages${path.sep}`) && /components\/Layout/.test(text)) {
    fail(`page imports the legacy layout: src/${relative}`);
  }
  if (/\buiRev\b/.test(text)) {
    fail(`route-era uiRev background reset returned in src/${relative}`);
  }
}

const quotaProviderConsumers = source
  .filter(([file, text]) => !file.endsWith(path.join('contexts', 'QuotaContext.jsx')) && /<QuotaProvider\b/.test(text))
  .map(([file]) => path.relative(root, file));
if (quotaProviderConsumers.length !== 1 || quotaProviderConsumers[0] !== path.join('app', 'AppProviders.jsx')) {
  fail(`QuotaProvider must exist once in AppProviders; found: ${quotaProviderConsumers.join(', ') || 'none'}`);
}

const queryProviderConsumers = source
  .filter(([file, text]) => !file.endsWith(path.join('data', 'QueryClientProvider.jsx')) && /<QueryClientProvider\b/.test(text))
  .map(([file]) => path.relative(root, file));
if (queryProviderConsumers.length !== 1 || queryProviderConsumers[0] !== path.join('app', 'AppProviders.jsx')) {
  fail(`QueryClientProvider must exist once in AppProviders; found: ${queryProviderConsumers.join(', ') || 'none'}`);
}

const backgroundConsumers = source
  .filter(([file, text]) => !file.endsWith(path.join('components', 'bgfx', 'BgFxCanvas.jsx')) && /from ['"].*BgFxCanvas['"]/.test(text))
  .map(([file]) => path.relative(root, file));
if (backgroundConsumers.length !== 1 || backgroundConsumers[0] !== path.join('components', 'shell', 'PersistentBackground.jsx')) {
  fail(`BgFxCanvas must be owned only by PersistentBackground; found: ${backgroundConsumers.join(', ') || 'none'}`);
}

const app = read('App.jsx');
if (!/lazy\(\(\) => import\(/.test(app)) fail('route-level lazy chunks are missing');
if (!/<Route element={<RootShell \/>}>/.test(app)) fail('persistent RootShell route is missing');

const index = read('index.js');
if (!/<AppProviders>/.test(index)) fail('global providers are not mounted above the route tree');
if (!/styles\/theme\.css/.test(index) || !/components\/shell\/shell\.css/.test(index)) {
  fail('split CSS modules are not loaded by index.js');
}

const globalCss = read('index.css').replace(/\/\*[\s\S]*?\*\//g, '')
  .replace(/@(?:import|tailwind|charset)\b[^;]*;/g, '').trim();
if (globalCss) {
  fail('index.css must remain an entrypoint for split styles');
}

const landingCss = read('features/landing/landing.css');
const landingUtilitySelectors = [...landingCss.matchAll(/([^{}]+)\{/g)]
  .map((match) => match[1].trim())
  .filter((selector) => selector.includes('[class*=\"'));
for (const selector of landingUtilitySelectors) {
  if (!selector.startsWith('.landing-page :where(') && !selector.startsWith('.dark .landing-page :where(')) {
    fail(`landing.css utility override escaped .landing-page scope: ${selector.split(/\r?\n/)[0]}`);
  }
}
const landingForeignClassSelectors = landingCss.split(/\r?\n/)
  .map((line) => line.trim())
  .filter((line) => line.startsWith('.'))
  .filter((line) => !line.startsWith('.landing-') && !line.startsWith('.dark .landing-'));
if (landingForeignClassSelectors.length) {
  fail(`landing.css owns non-landing class selectors: ${landingForeignClassSelectors.slice(0, 3).join(', ')}`);
}

const assignmentRuntimeTransport = [
  read('features/assignment-solve/AssignmentSolveFeature.jsx'),
  read('features/task-test/TaskTestSolve.jsx'),
  read('features/math-task/MathTaskSolve.jsx'),
  read('features/sql-task/SqlTaskSolve.jsx'),
  read('pages/AssignmentResultsPage.jsx'),
].join('\n');
for (const forbidden of [
  "api/solutions",
  "api/taskTests",
  "api/mathTasks",
  "api/imageTests",
  "/api/assignments/${assignmentId}/submit",
  "/api/solutions/sql",
  "/api/task-tests/",
  "/api/math-tasks/",
]) {
  if (assignmentRuntimeTransport.includes(forbidden)) {
    fail(`assignment runtime returned to legacy shared transport: ${forbidden}`);
  }
}
for (const required of ['api/codeAssignments', 'api/imageAssignments', 'api/testAssignments', 'api/mathAssignments', 'api/sqlAssignments']) {
  if (!source.some(([, text]) => text.includes(required))) {
    fail(`typed assignment transport is missing: ${required}`);
  }
}
for (const required of ['api/codeSolutions', 'api/imageSolutions', 'api/sqlSolutions']) {
  if (!assignmentRuntimeTransport.includes(required) && !source.some(([, text]) => text.includes(required))) {
    fail(`typed solution transport is missing: ${required}`);
  }
}
for (const [assignmentModule, forbiddenToken] of [
  ['api/codeAssignments.js', 'submitCodeSolution'],
  ['api/imageAssignments.js', 'submitImageSolution'],
  ['api/sqlAssignments.js', 'submitSqlSolution'],
]) {
  if (read(assignmentModule).includes(forbiddenToken)) {
    fail(`solution ownership leaked back into assignment transport: ${assignmentModule} -> ${forbiddenToken}`);
  }
}

const pageWrappers = [
  'pages/AssignmentSolvePage.jsx',
  'pages/AssignmentEditPage.jsx',
  'pages/CourseAssignmentsPage.jsx',
  'pages/TaskTestSolve.jsx',
  'pages/MathTaskSolve.jsx',
  'pages/TaskTestEditor.jsx',
  'pages/MathTaskEditor.jsx',
  'pages/SettingsPage.jsx',
  'pages/admin/AdminAnalyticsPage.jsx',
  'pages/admin/AdminSolutionsPage.jsx',
];
for (const relativePath of pageWrappers) {
  const text = read(relativePath);
  if (!importedSpecifiers(text).some((specifier) => specifier.includes('/features/'))) {
    fail(`route wrapper does not delegate to a feature: src/${relativePath}`);
  }
}

const authContext = read('auth/AuthContext.jsx');
if (/getMyUiSettings|tf-ui-settings-changed|UI_SETTINGS_KEY/.test(authContext)) {
  fail('AuthContext owns UI appearance side effects instead of authentication only');
}


require('./check-spa-routes');

console.log('Frontend architecture invariants OK');
