// Monaco bootstrap (local AMD build, works offline), themes, C# snippets and the file editor component.
import { html, useRef, useEffect, extOf } from './ui.js';
import { api, enc } from './api.js';
import { S, set, notify, markDirty, saveAndRun, isLocked, isStale, registerBufferReader, registerBufferReloader, run, openFile } from './store.js';

let monacoPromise = null;

export function loadMonaco() {
  if (monacoPromise) return monacoPromise;
  monacoPromise = new Promise((resolve, reject) => {
    const base = `${location.origin}/lib/monaco`;
    self.MonacoEnvironment = {
      getWorkerUrl: () => '/js/monaco-worker.js',
    };
    window.require.config({ paths: { vs: `${base}/vs` } });
    window.require(['vs/editor/editor.main'], () => {
      defineThemes(window.monaco);
      registerLanguageService(window.monaco);
      window.__pgMonacoTheme = (t) => window.monaco.editor.setTheme(t === 'light' ? 'pg-light' : 'pg-dark');
      resolve(window.monaco);
    }, reject);
  });
  return monacoPromise;
}

function defineThemes(m) {
  const common = [
    { token: 'comment', fontStyle: 'italic' },
    { token: 'keyword', fontStyle: '' },
  ];
  m.editor.defineTheme('pg-dark', {
    base: 'vs-dark', inherit: true,
    rules: [...common,
      { token: 'comment', foreground: '5c6b82' }, { token: 'keyword', foreground: 'c4a7ff' }, { token: 'string', foreground: '9ed99a' },
      { token: 'number', foreground: 'ffb86b' }, { token: 'type', foreground: '66d9e8' }, { token: 'type.identifier', foreground: '66d9e8' },
      { token: 'identifier', foreground: 'e6e9f2' }, { token: 'delimiter', foreground: '8a93a8' }, { token: 'operator', foreground: '9fb0d0' },
      { token: 'predefined', foreground: '7cb7ff' }, { token: 'tag', foreground: '7cb7ff' }, { token: 'attribute.name', foreground: 'ffb86b' },
    ],
    colors: {
      'editor.background': '#0d1017', 'editor.foreground': '#e6e9f2', 'editorLineNumber.foreground': '#3a4256', 'editorLineNumber.activeForeground': '#8a93a8',
      'editor.lineHighlightBackground': '#141925', 'editor.lineHighlightBorder': '#00000000', 'editor.selectionBackground': '#8b6bff40', 'editor.inactiveSelectionBackground': '#8b6bff22',
      'editorCursor.foreground': '#a78bff', 'editorIndentGuide.background1': '#1b2130', 'editorIndentGuide.activeBackground1': '#2e3850',
      'editorWidget.background': '#151923', 'editorWidget.border': '#2a3040', 'editorSuggestWidget.background': '#151923', 'editorSuggestWidget.border': '#2a3040',
      'editorSuggestWidget.selectedBackground': '#8b6bff30', 'editorHoverWidget.background': '#151923', 'editorHoverWidget.border': '#2a3040',
      'scrollbarSlider.background': '#2a304080', 'scrollbarSlider.hoverBackground': '#3a4256a0', 'editorGutter.background': '#0d1017',
      'editorBracketMatch.background': '#8b6bff30', 'editorBracketMatch.border': '#8b6bff80', 'input.background': '#0d1017', 'input.border': '#2a3040',
    },
  });
  m.editor.defineTheme('pg-light', {
    base: 'vs', inherit: true,
    rules: [...common,
      { token: 'comment', foreground: '8a93a8' }, { token: 'keyword', foreground: '6d3fe0' }, { token: 'string', foreground: '2e8b57' },
      { token: 'number', foreground: 'c75b00' }, { token: 'type', foreground: '0b7285' }, { token: 'type.identifier', foreground: '0b7285' },
    ],
    colors: {
      'editor.background': '#fbfbfd', 'editor.lineHighlightBackground': '#f0f2f8', 'editor.lineHighlightBorder': '#00000000',
      'editorLineNumber.foreground': '#b5bccd', 'editorCursor.foreground': '#6d4aff', 'editor.selectionBackground': '#6d4aff30',
      'editorGutter.background': '#fbfbfd',
    },
  });
}

// ───────────── completions: snippets + the Pg API (no language server, but fast and offline) ─────────────
const SNIPPETS = [
  ['cw', 'Console.WriteLine(${1});', 'Console.WriteLine'],
  ['prop', 'public ${1:string} ${2:Name} { get; set; }', 'Auto property'],
  ['foreach', 'foreach (var ${1:item} in ${2:items})\n{\n\t$0\n}', 'foreach loop'],
  ['for', 'for (var ${1:i} = 0; ${1:i} < ${2:n}; ${1:i}++)\n{\n\t$0\n}', 'for loop'],
  ['record', 'public record ${1:Name}(${2:int Id});', 'record'],
  ['class', 'public class ${1:Name}\n{\n\t$0\n}', 'class'],
  ['try', 'try\n{\n\t$1\n}\ncatch (${2:Exception} ex)\n{\n\t$0\n}', 'try / catch'],
  ['pgbench', 'Pg.Bench("${1:name}", () => ${2:expression});', 'Benchmark an expression'],
  ['pgsection', 'Pg.Section("${1:title}");', 'Start a comparison group'],
  ['pgtime', 'Pg.Time("${1:name}", () => ${2:expression});', 'Time one call (cold)'],
  ['dump', '${1:value}.Dump("${2:label}");', 'Show in Tables'],
  ['linq', '${1:source}\n\t.Where(${2:x} => ${3:true})\n\t.Select(${2:x} => ${4:x})\n\t.ToList()', 'LINQ query'],
  ['dbctx', 'public class ${1:App}Context : DbContext\n{\n\tpublic DbSet<${2:Entity}> ${3:Items} => Set<${2:Entity}>();\n\n\tprotected override void OnConfiguring(DbContextOptionsBuilder options)\n\t\t=> options.UseSqlite(Pg.SqliteConnectionString).UsePgProfiler();\n}', 'EF Core DbContext (SQLite + profiler)'],
];

const MEMBERS = {
  Pg: [
    ['Bench', 'Bench("${1:name}", () => ${2:expr})', 'Steady-state benchmark: warm-up, samples, p95, allocations'],
    ['BenchAsync', 'BenchAsync("${1:name}", async () => ${2:await Task.Delay(1)})', 'Benchmark an async operation'],
    ['Time', 'Time("${1:name}", () => ${2:expr})', 'Time a single call (includes JIT)'],
    ['TimeAsync', 'TimeAsync("${1:name}", async () => ${2:expr})', 'Time a single async call'],
    ['Section', 'Section("${1:title}")', 'Group the benchmarks that follow'],
    ['Table', 'Table(${1:rows}, "${2:title}")', 'Show a sequence in the Tables tab'],
    ['Dump', 'Dump(${1:value}, "${2:label}")', 'Show any object as JSON'],
    ['Connection', 'Connection("${1:default}")', 'Connection string of a linked database'],
    ['SqlitePath', 'SqlitePath', 'Path of the project data.db'],
    ['SqliteConnectionString', 'SqliteConnectionString', 'Connection string for data.db'],
  ],
  Console: [['WriteLine', 'WriteLine(${1})', ''], ['Write', 'Write(${1})', ''], ['ReadLine', 'ReadLine()', 'Reads a line (use the input box under Output)'], ['Error', 'Error.WriteLine(${1})', '']],
  Enumerable: [['Range', 'Range(${1:0}, ${2:100})', ''], ['Repeat', 'Repeat(${1:x}, ${2:10})', ''], ['Empty', 'Empty<${1:int}>()', '']],
  Task: [['Delay', 'Delay(${1:100})', ''], ['WhenAll', 'WhenAll(${1})', ''], ['WhenAny', 'WhenAny(${1})', ''], ['Run', 'Run(() => ${1})', ''], ['FromResult', 'FromResult(${1})', '']],
  Math: [['Sqrt', 'Sqrt(${1})', ''], ['Pow', 'Pow(${1}, ${2})', ''], ['Round', 'Round(${1}, ${2:2})', ''], ['Max', 'Max(${1}, ${2})', ''], ['Min', 'Min(${1}, ${2})', ''], ['Abs', 'Abs(${1})', '']],
};

// Static fallback (used until the language service is ready, e.g. before the first restore finishes).
function staticSuggestions(m, model, pos) {
  const word = model.getWordUntilPosition(pos);
  const range = { startLineNumber: pos.lineNumber, endLineNumber: pos.lineNumber, startColumn: word.startColumn, endColumn: word.endColumn };
  const before = model.getLineContent(pos.lineNumber).slice(0, word.startColumn - 1);
  const owner = /([A-Za-z_]\w*)\.$/.exec(before)?.[1];
  const Kind = m.languages.CompletionItemKind;
  const Rule = m.languages.CompletionItemInsertTextRule.InsertAsSnippet;
  if (owner && MEMBERS[owner]) {
    return MEMBERS[owner].map(([label, text, doc]) => ({ label, kind: Kind.Method, insertText: text, insertTextRules: Rule, documentation: doc, detail: owner, range, sortText: '0' + label }));
  }
  if (owner) return [];
  return [
    ...snippetItems(m, range),
    ...Object.keys(MEMBERS).map((label) => ({ label, kind: Kind.Class, insertText: label, range, sortText: '1' + label })),
  ];
}

function snippetItems(m, range) {
  const Kind = m.languages.CompletionItemKind;
  const Rule = m.languages.CompletionItemInsertTextRule.InsertAsSnippet;
  return SNIPPETS.map(([label, text, doc]) => ({ label, kind: Kind.Snippet, insertText: text, insertTextRules: Rule, detail: doc, documentation: doc, range, sortText: 'zz' + label }));
}

// ───────────── C# language service (Roslyn, through the local API) ─────────────
const CS_KIND = {
  method: 'Method', class: 'Class', struct: 'Struct', interface: 'Interface', enum: 'Enum', enummember: 'EnumMember', property: 'Property',
  field: 'Field', constant: 'Constant', event: 'Event', variable: 'Variable', keyword: 'Keyword', module: 'Module', typeparameter: 'TypeParameter',
  snippet: 'Snippet', text: 'Text',
};

function pathOfModel(model) {
  for (const [path, e] of models) if (e.model === model && path.toLowerCase().endsWith('.cs')) return path;
  return null;
}

/** POST to /code/<what> for a C# model; the AbortController follows Monaco's cancellation token. */
function codeCall(what, model, extra, token) {
  const path = pathOfModel(model);
  if (!path || !S.project) return Promise.resolve(null);
  const ac = new AbortController();
  token?.onCancellationRequested(() => ac.abort());
  return api.post(`/api/projects/${enc(S.project)}/code/${what}`, { path, text: model.getValue(), ...extra }, ac.signal).catch(() => null);
}

function registerLanguageService(m) {
  const Kind = m.languages.CompletionItemKind;
  const rangeOf = (model, start, end) => {
    const a = model.getPositionAt(start), b = model.getPositionAt(end);
    return new m.Range(a.lineNumber, a.column, b.lineNumber, b.column);
  };

  m.languages.registerCompletionItemProvider('csharp', {
    triggerCharacters: ['.'],
    async provideCompletionItems(model, pos, ctx, token) {
      const word = model.getWordUntilPosition(pos);
      const wordRange = { startLineNumber: pos.lineNumber, endLineNumber: pos.lineNumber, startColumn: word.startColumn, endColumn: word.endColumn };
      const trigger = ctx.triggerKind === m.languages.CompletionTriggerKind.TriggerCharacter ? ctx.triggerCharacter : null;
      const r = await codeCall('complete', model, { offset: model.getOffsetAt(pos), trigger }, token);
      if (!r || !r.ready) return { suggestions: staticSuggestions(m, model, pos), incomplete: true }; // retry as the user keeps typing
      const start = model.getPositionAt(r.start);
      const insert = new m.Range(start.lineNumber, start.column, pos.lineNumber, pos.column);
      const replace = new m.Range(start.lineNumber, start.column, pos.lineNumber, Math.max(pos.column, word.endColumn));
      const range = { insert, replace };
      const memberAccess = model.getValueInRange(new m.Range(start.lineNumber, Math.max(1, start.column - 1), start.lineNumber, start.column)) === '.';
      const suggestions = r.items.map((it, i) => ({
        label: it.suffix ? { label: it.label, detail: it.suffix } : it.label,
        kind: Kind[CS_KIND[it.kind] || 'Text'],
        insertText: it.insert ?? it.label,
        filterText: it.filter,
        sortText: it.sort,
        preselect: it.pre === true,
        detail: it.detail,
        range,
        _pg: { rid: r.rid, i },
      }));
      if (!memberAccess) suggestions.push(...snippetItems(m, wordRange));
      return { suggestions };
    },
    async resolveCompletionItem(item, token) {
      if (!item._pg || !S.project) return item;
      const ac = new AbortController();
      token?.onCancellationRequested(() => ac.abort());
      const res = await api.post(`/api/projects/${enc(S.project)}/code/resolve`, { rid: item._pg.rid, index: item._pg.i }, ac.signal).catch(() => null);
      if (res) {
        if (res.detail) item.detail = res.detail;
        if (res.documentation) item.documentation = { value: res.documentation };
      }
      return item;
    },
  });

  m.languages.registerHoverProvider('csharp', {
    async provideHover(model, pos, token) {
      const r = await codeCall('hover', model, { offset: model.getOffsetAt(pos) }, token);
      if (!r) return null;
      return { range: rangeOf(model, r.start, r.end), contents: [{ value: r.markdown }] };
    },
  });

  // Server edits are 1-based ranges, like Monaco's.
  const toEdit = (e) => ({ range: new m.Range(e.l1, e.c1, e.l2, e.c2), text: e.text });

  m.languages.registerDocumentFormattingEditProvider('csharp', {
    async provideDocumentFormattingEdits(model, options, token) {
      return (await codeCall('format', model, { offset: 0 }, token))?.map(toEdit) ?? [];
    },
  });

  m.languages.registerCodeActionProvider('csharp', {
    async provideCodeActions(model, range, context, token) {
      const none = { actions: [], dispose() {} };
      if (!context.markers.length) return none; // fixes only apply to errors and warnings; skip the round trip otherwise
      const version = model.getVersionId();
      const fixes = await codeCall('fixes', model, {
        offset: model.getOffsetAt(range.getStartPosition()), end: model.getOffsetAt(range.getEndPosition()),
      }, token);
      return {
        actions: (fixes || []).map((f) => ({
          title: f.title,
          kind: 'quickfix',
          diagnostics: context.markers,
          edit: { edits: f.edits.map((e) => ({ resource: model.uri, textEdit: toEdit(e), versionId: version })) },
        })),
        dispose() {},
      };
    },
  });

  m.languages.registerSignatureHelpProvider('csharp', {
    signatureHelpTriggerCharacters: ['(', ','],
    signatureHelpRetriggerCharacters: [')'],
    async provideSignatureHelp(model, pos, token) {
      const r = await codeCall('signature', model, { offset: model.getOffsetAt(pos) }, token);
      if (!r || !r.signatures?.length) return null;
      return {
        value: {
          signatures: r.signatures.map((s) => ({
            label: s.label,
            documentation: s.doc ? { value: s.doc } : undefined,
            parameters: s.params.map((p) => ({ label: p.label, documentation: p.doc ? { value: p.doc } : undefined })),
          })),
          activeSignature: r.active,
          activeParameter: r.activeParam,
        },
        dispose() {},
      };
    },
  });
}

// Live diagnostics: semantic errors while typing, drawn as their own marker layer (the build's markers stay as they are).
const diagTimers = new Map();
const diagState = new Map(); // path -> { seq, retries }

function scheduleDiagnostics(path, delay = 700) {
  if (!path.toLowerCase().endsWith('.cs')) return;
  clearTimeout(diagTimers.get(path));
  diagTimers.set(path, setTimeout(() => runDiagnostics(path), delay));
}

async function runDiagnostics(path) {
  const m = window.monaco;
  const entry = models.get(path);
  if (!m || !entry || !S.project) return;
  const st = diagState.get(path) || { seq: 0, retries: 0 };
  diagState.set(path, st);
  const seq = ++st.seq;
  const version = entry.model.getVersionId();
  const project = S.project;
  const res = await api.post(`/api/projects/${enc(project)}/code/diagnostics`, { path, text: entry.model.getValue() }).catch(() => null);
  if (seq !== st.seq || !models.has(path) || S.project !== project) return; // a newer request is in flight
  if (res === null) { // not ready yet (restoring, loading references): try again a few times
    if (st.retries++ < 6) scheduleDiagnostics(path, 2500);
    return;
  }
  st.retries = 0;
  if (entry.model.getVersionId() !== version) return; // the text moved on; the next run will cover it
  m.editor.setModelMarkers(entry.model, 'build', []); // the live result supersedes the last build's markers
  m.editor.setModelMarkers(entry.model, 'csharp', res.map((d) => ({
    severity: d.sev === 'error' ? m.MarkerSeverity.Error : m.MarkerSeverity.Warning,
    message: `${d.code}: ${d.msg}`,
    startLineNumber: d.l1, startColumn: d.c1, endLineNumber: d.l2, endColumn: d.c2,
    source: 'C#',
  })));
}

// ───────────── models ─────────────
const models = new Map(); // path -> { model, view }
let editor = null;
let pendingReveal = null;
let loadedProject = null;

const LANG = { cs: 'csharp', csproj: 'xml', props: 'xml', targets: 'xml', xml: 'xml', config: 'xml', json: 'json', md: 'markdown', sql: 'sql', razor: 'razor', cshtml: 'razor', html: 'html', css: 'css', js: 'javascript', yml: 'yaml', yaml: 'yaml', txt: 'plaintext', http: 'plaintext', csx: 'csharp' };
export const languageOf = (path) => LANG[extOf(path)] || 'plaintext';

window.__pgDisposeModel = (path) => { const e = models.get(path); if (e) { e.model.dispose(); models.delete(path); } };

export function gotoLocation(path, line, col) {
  pendingReveal = { path, line, col };
  openFile(path);
  if (editor && S.active === 'file:' + path) revealPending();
}

function revealPending() {
  if (!pendingReveal || !editor) return;
  const { line, col } = pendingReveal;
  pendingReveal = null;
  editor.revealLineInCenter(Math.max(1, line));
  editor.setPosition({ lineNumber: Math.max(1, line), column: Math.max(1, col) });
  editor.focus();
}

window.__pgApplyDiagnostics = applyDiagnostics;
window.__pgClearMarkers = () => { if (!window.monaco) return; for (const { model } of models.values()) window.monaco.editor.setModelMarkers(model, 'build', []); };

function applyDiagnostics() {
  const m = window.monaco;
  if (!m) return;
  for (const [path, { model }] of models) {
    const markers = S.run.diags.filter((d) => d.file === path && d.line > 0).map((d) => ({
      severity: d.sev === 'error' ? m.MarkerSeverity.Error : m.MarkerSeverity.Warning,
      message: `${d.code}: ${d.msg}`,
      startLineNumber: d.line, startColumn: d.col,
      endLineNumber: d.endLine || d.line, endColumn: d.endCol || Math.max(d.col + 1, (model.getLineMaxColumn(d.line) || d.col + 1)),
      source: 'build',
    }));
    m.editor.setModelMarkers(model, 'build', markers);
  }
}

async function ensureModel(path) {
  let entry = models.get(path);
  if (entry) return entry;
  const m = window.monaco;
  const { content } = await api.get(`/api/projects/${enc(S.project)}/file?path=${enc(path)}`);
  const uri = m.Uri.parse(`file:///${enc(S.project)}/${path.split('/').map(enc).join('/')}`);
  const existing = m.editor.getModel(uri);
  if (existing) existing.dispose();
  const model = m.editor.createModel(content, languageOf(path), uri);
  model.onDidChangeContent(() => { if (model !== reloading) markDirty(path); scheduleDiagnostics(path); });
  entry = { model, view: null };
  models.set(path, entry);
  applyDiagnostics();
  scheduleDiagnostics(path, 1200);
  return entry;
}

let reloading = null; // the model taking the server's text: there is nothing in it to save back
registerBufferReader((path) => models.get(path)?.model.getValue() ?? null);
registerBufferReloader(async (path) => {
  const model = models.get(path)?.model;
  if (!model) return; // not open: it is read from disk when it is
  const { content } = await api.get(`/api/projects/${enc(S.project)}/file?path=${enc(path)}`);
  if (model.getValue() === content) return;
  model.pushStackElement(); // its own undo step, apart from what was typed before
  reloading = model;
  try { model.pushEditOperations([], [{ range: model.getFullModelRange(), text: content }], () => null); }
  finally { reloading = null; } // left set, nothing typed in this model would ever be saved
  model.pushStackElement();
});

let current = null;
async function showFile(path) {
  if (!editor) return;
  if (current && models.get(current)) models.get(current).view = editor.saveViewState();
  try {
    const entry = await ensureModel(path);
    if (S.active !== 'file:' + path) return;
    editor.setModel(entry.model);
    if (entry.view) editor.restoreViewState(entry.view);
    current = path;
    revealPending();
  } catch (e) {
    console.error(e);
  }
}

const OPTIONS = {
  fontFamily: '"JetBrains Mono", ui-monospace, Menlo, Consolas, monospace', fontSize: 13, lineHeight: 21, fontLigatures: true,
  minimap: { enabled: false }, scrollBeyondLastLine: false, automaticLayout: true, smoothScrolling: true,
  cursorSmoothCaretAnimation: 'on', cursorBlinking: 'smooth', renderLineHighlight: 'all', padding: { top: 14, bottom: 14 },
  bracketPairColorization: { enabled: true }, guides: { indentation: true, bracketPairs: false }, tabSize: 4, insertSpaces: true,
  quickSuggestions: { other: true, comments: false, strings: false }, suggestOnTriggerCharacters: true, wordBasedSuggestions: 'off',
  scrollbar: { verticalScrollbarSize: 10, horizontalScrollbarSize: 10 }, overviewRulerLanes: 0, hideCursorInOverviewRuler: true,
  glyphMargin: true, folding: true, renderWhitespace: 'none', mouseWheelZoom: true, fixedOverflowWidgets: true,
};

export function EditorView({ visible }) {
  const host = useRef(null);

  useEffect(() => {
    let disposed = false;
    loadMonaco().then((m) => {
      if (disposed || !host.current) return;
      editor = m.editor.create(host.current, { ...OPTIONS, model: null, theme: S.theme === 'light' ? 'pg-light' : 'pg-dark' });
      editor.addCommand(m.KeyMod.CtrlCmd | m.KeyCode.Enter, () => run());
      editor.addCommand(m.KeyMod.CtrlCmd | m.KeyCode.KeyS, () => { const p = current; if (p) saveAndRun(p); });
      editor.addCommand(m.KeyMod.CtrlCmd | m.KeyCode.KeyK, () => set({ palette: true }));
      set({ editorReady: true });
    });
    return () => { disposed = true; };
  }, []);

  // switch model when the active tab or the project changes
  const tab = S.tabs.find((t) => t.id === S.active);
  const path = tab?.kind === 'file' ? tab.path : null;

  useEffect(() => {
    if (S.project !== loadedProject) {
      loadedProject = S.project;
      for (const { model } of models.values()) model.dispose();
      models.clear();
      diagTimers.forEach(clearTimeout); diagTimers.clear(); diagState.clear();
      if (S.project) api.post(`/api/projects/${enc(S.project)}/code/open`).catch(() => {}); // warm Roslyn up in the background
      current = null;
      if (editor) editor.setModel(null);
    }
    if (path && S.editorReady) showFile(path);
  }, [path, S.project, S.editorReady]);

  useEffect(() => { if (visible && editor) editor.layout(); }, [visible]);

  const readOnly = isLocked(path) || isStale(path); // the server is rewriting it, or did and it is not read yet
  useEffect(() => { editor?.updateOptions({ readOnly }); }, [readOnly, S.editorReady]);

  return html`<div class="editor-host" ref=${host} style=${{ display: visible ? 'block' : 'none' }}></div>`;
}
