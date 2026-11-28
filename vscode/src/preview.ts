import * as path from 'path';
import * as vscode from 'vscode';
import { LanguageClient, WorkspaceEdit as LspWorkspaceEdit } from 'vscode-languageclient/node';

interface FrameParams { uri: string; width: number; height: number; scale: number; data: string }
interface StatusParams { uri: string; status: string; host?: string; message?: string; line?: number; character?: number; url?: string }
interface PickResult { error?: string; line?: number; character?: number; type?: string; x?: number; y?: number; width?: number; height?: number }
interface HostItem { path: string; name: string; current: boolean }
interface Size { width: number; height: number }
interface DesignRequest { line: number; character: number; dx?: number; dy?: number; dropX?: number; dropY?: number; width?: number; height?: number; expectX?: number; expectY?: number }

/** Device sizes the design can be previewed at (the same list as in the Visual Studio extension). */
const formFactors: { name: string; size?: Size }[] = [
    { name: 'Design size' },
    { name: 'Small phone', size: { width: 360, height: 640 } },
    { name: 'Phone', size: { width: 390, height: 844 } },
    { name: 'Tablet', size: { width: 820, height: 1180 } },
    { name: '720p', size: { width: 1280, height: 720 } },
    { name: '1080p', size: { width: 1920, height: 1080 } },
    { name: '4K', size: { width: 3840, height: 2160 } },
];

/**
 * The live preview: a webview beside the editor that draws the frames the language server forwards from Avalonia's
 * designer host, sends pointer input back, and goes to an element's markup on Ctrl+Click.
 */
export class PreviewPanel {
    private static current: PreviewPanel | undefined;

    static register(context: vscode.ExtensionContext, withClient: () => Promise<LanguageClient | undefined>): void {
        let hooked = false;
        const ensureHooks = (client: LanguageClient): void => {
            if (hooked) {
                return;
            }
            hooked = true;
            client.onNotification('avalonia/preview/frame', (p: FrameParams) => PreviewPanel.current?.onFrame(p));
            client.onNotification('avalonia/preview/status', (p: StatusParams) => PreviewPanel.current?.onStatus(p));
        };

        context.subscriptions.push(
            vscode.commands.registerCommand('avaloniavs.showPreview', async () => {
                const editor = vscode.window.activeTextEditor;
                if (!editor || editor.document.languageId !== 'axaml') {
                    void vscode.window.showInformationMessage('Avalonia: open an .axaml file to preview it.');
                    return;
                }
                const client = await withClient();
                if (!client) {
                    void vscode.window.showErrorMessage('Avalonia: the language server is not running (see "Avalonia: Show Log").');
                    return;
                }
                ensureHooks(client);
                if (PreviewPanel.current) {
                    PreviewPanel.current.show(editor.document);
                } else {
                    PreviewPanel.current = new PreviewPanel(client, editor.document);
                }
            }),
            vscode.commands.registerCommand('avaloniavs.restartPreview', () => PreviewPanel.current?.restart()),
            // For tests and key bindings: pick the element at (x, y), then move it by (dx, dy) / drop it at (dropX, dropY),
            // or resize it to width / height. Returns what was done.
            vscode.commands.registerCommand('avaloniavs.previewDesign', async (args: { action: 'move' | 'resize'; x: number; y: number } & Partial<DesignRequest>) => {
                const panel = PreviewPanel.current;
                if (!panel || !args) {
                    return undefined;
                }
                const pick = await panel.client.sendRequest<PickResult | null>('avalonia/preview/pick', { uri: panel.uri, x: args.x, y: args.y });
                if (!pick || pick.error || pick.line === undefined) {
                    return pick?.error ?? 'No element found.';
                }
                const { action, x, y, ...rest } = args;
                void x; void y;
                return panel.design(action, { ...rest, line: pick.line, character: pick.character ?? 0 });
            }),
            // "Place in Preview" on a toolbox item (or with {fullName, name}): the next click in the preview puts it there.
            vscode.commands.registerCommand('avaloniavs.placeControl', (item?: { fullName: string; name: string }, at?: { x: number; y: number }) => {
                if (!item?.fullName) {
                    return undefined;
                }
                if (!PreviewPanel.current) {
                    void vscode.window.showInformationMessage('Avalonia: show the preview first (Avalonia: Show Preview).');
                    return undefined;
                }
                // With a position (tests, key bindings) it is placed right away.
                return at ? PreviewPanel.current.place(item.fullName, at.x, at.y) : PreviewPanel.current.arm(item.fullName, item.name);
            }),
            // For tests and key bindings: the same as using the toolbar.
            vscode.commands.registerCommand('avaloniavs.previewOptions', (options: object) => PreviewPanel.current?.panel.webview.postMessage({ type: 'set', ...options })),
            vscode.workspace.onDidChangeConfiguration(e => {
                if (e.affectsConfiguration('avaloniavs.preview.method')) {
                    PreviewPanel.current?.restart();
                }
            }),
        );
    }

    private readonly panel: vscode.WebviewPanel;
    private document: vscode.TextDocument;
    private ready = false;
    private devicePixelRatio = 1;
    private zoom = 1;
    private theme: string;
    private size: Size | null = null;
    private host: string | undefined;
    private browserOpened = false;
    private armed: string | undefined;
    private ownEdit = false;
    private frameWaiters: (() => void)[] = [];

    private constructor(readonly client: LanguageClient, document: vscode.TextDocument) {
        this.document = document;
        const config = vscode.workspace.getConfiguration('avaloniavs');
        this.theme = config.get<string>('preview.theme') ?? 'None';
        this.panel = vscode.window.createWebviewPanel('avaloniavs.preview', this.title(), { viewColumn: vscode.ViewColumn.Beside, preserveFocus: true },
            { enableScripts: true, retainContextWhenHidden: true });
        this.panel.webview.html = html(this.panel.webview, this.theme, config.get<string>('preview.defaultZoom') ?? 'fit');
        this.panel.webview.onDidReceiveMessage(m => void this.onMessage(m));
        // A selection frame shows where an element was: any other edit of the document makes it stale.
        const edits = vscode.workspace.onDidChangeTextDocument(e => {
            if (e.document === this.document && !this.ownEdit && e.contentChanges.length > 0) {
                void this.panel.webview.postMessage({ type: 'deselect' });
            }
        });
        this.panel.onDidDispose(() => {
            edits.dispose();
            void this.client.sendRequest('avalonia/preview/stop', { uri: this.uri }).then(undefined, () => undefined);
            if (PreviewPanel.current === this) {
                PreviewPanel.current = undefined;
            }
        });
    }

    get uri(): string {
        return this.document.uri.toString();
    }

    private title(): string {
        return `Preview ${path.basename(this.document.fileName)}`;
    }

    private get scale(): number {
        return this.devicePixelRatio * this.zoom;
    }

    private get method(): string {
        return vscode.workspace.getConfiguration('avaloniavs').get<string>('preview.method') === 'html' ? 'html' : 'remote';
    }

    /** Shows the panel, switching it to another document when needed. */
    show(document: vscode.TextDocument): void {
        if (document.uri.toString() !== this.uri) {
            void this.client.sendRequest('avalonia/preview/stop', { uri: this.uri });
            this.document = document;
            this.host = undefined;
            this.browserOpened = false;
            this.panel.title = this.title();
            void this.panel.webview.postMessage({ type: 'clear' });
            void this.start();
        }
        this.panel.reveal(undefined, true);
    }

    /** The next click in the preview places a control of this type there. */
    arm(type: string, label: string): void {
        this.armed = type;
        this.panel.reveal(undefined, false);
        void this.panel.webview.postMessage({ type: 'arm', label });
    }

    /** Adds a control at a point of the preview: into the panel under it, after the element that was hit. */
    async place(type: string, x: number, y: number): Promise<string> {
        const result = await this.client.sendRequest<{ error?: string; message?: string; edit?: LspWorkspaceEdit; newOffset?: number }>(
            'avalonia/preview/place', { uri: this.uri, x, y, type });
        if (!result || result.error || !result.edit) {
            const text = result?.error ?? 'It could not be placed.';
            void this.panel.webview.postMessage({ type: 'notice', text });
            return text;
        }
        await vscode.workspace.applyEdit(await this.client.protocol2CodeConverter.asWorkspaceEdit(result.edit));
        void this.panel.webview.postMessage({ type: 'notice', text: result.message ?? '' });
        if (result.newOffset !== undefined && result.newOffset >= 0) {
            const position = this.document.positionAt(result.newOffset);
            await this.reveal(position.line, position.character);
        }
        return result.message ?? '';
    }

    restart(): void {
        void this.panel.webview.postMessage({ type: 'clear' });
        void this.start();
    }

    private async start(): Promise<void> {
        if (!this.ready) {
            return;
        }
        const uri = this.uri;
        await this.client.sendRequest('avalonia/preview/start', { uri, scale: this.scale, theme: this.theme, size: this.size, method: this.method, host: this.host });
        // Which applications can host this document (more than one: the toolbar offers the choice).
        const hosts = await this.client.sendRequest<HostItem[]>('avalonia/hosts', { uri });
        if (uri === this.uri) {
            void this.panel.webview.postMessage({ type: 'hosts', items: hosts ?? [] });
        }
    }

    private onFrame(p: FrameParams): void {
        if (p.uri === this.uri) {
            for (const resolve of this.frameWaiters.splice(0)) {
                resolve();
            }
            void this.panel.webview.postMessage({ type: 'frame', width: p.width, height: p.height, scale: p.scale, data: p.data });
        }
    }

    private onStatus(p: StatusParams): void {
        if (p.uri !== this.uri) {
            return;
        }
        if (p.status === 'html' && p.url) {
            // The designer host serves the preview itself: show it in the browser (once per document).
            void this.panel.webview.postMessage({ type: 'html', url: p.url });
            if (!this.browserOpened) {
                this.browserOpened = true;
                void vscode.env.openExternal(vscode.Uri.parse(p.url));
            }
            return;
        }
        void this.panel.webview.postMessage({ type: 'status', status: p.status, message: p.message, line: p.line, character: p.character });
    }

    private async onMessage(m: { type: string; [key: string]: unknown }): Promise<void> {
        switch (m.type) {
            case 'ready':
                this.ready = true;
                this.devicePixelRatio = Number(m.devicePixelRatio) || 1;
                this.zoom = Number(m.zoom) || 1;
                await this.start();
                break;
            case 'options':
                this.zoom = Number(m.zoom) || 1;
                this.theme = String(m.theme ?? this.theme);
                this.size = (m.size as Size | null) ?? null;
                this.devicePixelRatio = Number(m.devicePixelRatio) || this.devicePixelRatio;
                await this.client.sendRequest('avalonia/preview/options', { uri: this.uri, scale: this.scale, theme: this.theme, size: this.size });
                break;
            case 'host':
                this.host = String(m.path);
                this.restart();
                break;
            case 'restart':
                this.restart();
                break;
            case 'place':
                if (this.armed) {
                    const type = this.armed;
                    this.armed = undefined;
                    await this.place(type, Number(m.x), Number(m.y));
                }
                break;
            case 'disarm':
                this.armed = undefined;
                break;
            case 'build':
                await this.client.sendRequest('avalonia/preview/build', { uri: this.uri });
                break;
            case 'log':
                this.client.outputChannel.show();
                break;
            case 'open':
                void vscode.env.openExternal(vscode.Uri.parse(String(m.url)));
                break;
            case 'input':
                void this.client.sendRequest('avalonia/preview/input', { uri: this.uri, ...(m.event as object) });
                break;
            case 'pick': {
                const result = await this.client.sendRequest<PickResult | null>('avalonia/preview/pick', { uri: this.uri, x: m.x, y: m.y });
                if (!result || result.error || result.line === undefined) {
                    void this.panel.webview.postMessage({ type: 'notice', text: result?.error ?? 'No element found.' });
                    void this.panel.webview.postMessage({ type: 'deselect' });
                    break;
                }
                this.select(result);
                await this.reveal(result.line, result.character ?? 0);
                break;
            }
            case 'move':
            case 'resize':
                await this.design(m.type, m as unknown as DesignRequest);
                break;
            case 'goto':
                await this.reveal(Number(m.line), Number(m.character));
                break;
        }
    }

    /** Shows the selection frame (with its handles) around a picked element. */
    private select(result: PickResult): void {
        void this.panel.webview.postMessage({
            type: 'highlight', x: result.x, y: result.y, width: result.width, height: result.height, label: result.type,
            line: result.line, character: result.character ?? 0,
        });
    }

    /**
     * The selected element was dragged (move) or one of its handles was (resize): the language server works out the
     * edit, it is applied, and the element is selected again where it is now.
     */
    async design(action: 'move' | 'resize', request: DesignRequest): Promise<string> {
        const result = await this.client.sendRequest<{ error?: string; message?: string; edit?: LspWorkspaceEdit; newOffset?: number }>(
            `avalonia/preview/${action}`, { uri: this.uri, ...request });
        if (!result || result.error || !result.edit) {
            const text = result?.error ?? 'It could not be changed.';
            void this.panel.webview.postMessage({ type: 'notice', text });
            void this.panel.webview.postMessage({ type: 'reselect' }); // the frame goes back to where the element is
            return text;
        }
        const nextFrame = new Promise<void>(resolve => {
            this.frameWaiters.push(resolve);
            setTimeout(resolve, 4000);
        });
        this.ownEdit = true;
        try {
            await vscode.workspace.applyEdit(await this.client.protocol2CodeConverter.asWorkspaceEdit(result.edit));
        } finally {
            this.ownEdit = false;
        }
        void this.panel.webview.postMessage({ type: 'notice', text: result.message ?? '' });
        const moved = result.newOffset !== undefined && result.newOffset >= 0 ? this.document.positionAt(result.newOffset) : undefined;
        if (moved) {
            await this.reveal(moved.line, moved.character, true);
        }
        // Select it again once the preview shows the change: it is the element at the expected point if that is
        // the one whose markup is at the new position.
        await nextFrame;
        let reselected = false;
        for (let attempt = 0; attempt < 6 && moved && request.expectX !== undefined && !reselected; attempt++) {
            const pick = await this.client.sendRequest<PickResult | null>('avalonia/preview/pick', { uri: this.uri, x: request.expectX, y: request.expectY });
            if (pick && !pick.error && pick.line === moved.line && (pick.character ?? 0) === moved.character) {
                this.select(pick);
                reselected = true;
            } else {
                await new Promise(resolve => setTimeout(resolve, 250));
            }
        }
        if (!reselected) {
            void this.panel.webview.postMessage({ type: 'deselect' });
        }
        return result.message ?? '';
    }

    /** Puts the caret at a position of the previewed document, in the editor that shows it. */
    private async reveal(line: number, character: number, keepFocus = false): Promise<void> {
        const position = new vscode.Position(line, character);
        const shown = vscode.window.visibleTextEditors.find(e => e.document.uri.toString() === this.uri);
        const editor = await vscode.window.showTextDocument(this.document, { viewColumn: shown?.viewColumn ?? vscode.ViewColumn.One, preserveFocus: keepFocus });
        editor.selection = new vscode.Selection(position, position);
        editor.revealRange(new vscode.Range(position, position), vscode.TextEditorRevealType.InCenterIfOutsideViewport);
    }
}

function html(webview: vscode.Webview, theme: string, defaultZoom: string): string {
    const nonce = Array.from({ length: 32 }, () => 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'[Math.floor(Math.random() * 62)]).join('');
    const option = (value: string, label: string, selected: string): string => `<option value="${value}"${value === selected ? ' selected' : ''}>${label}</option>`;
    const zooms = [0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3];
    const zoom = zooms.map(String).includes(defaultZoom) ? defaultZoom : 'fit';
    const sizes = formFactors.map((f, i) => option(String(i), f.size ? `${f.name} (${f.size.width}×${f.size.height})` : f.name, '0')).join('');
    return `<!DOCTYPE html>
<html>
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'nonce-${nonce}'; script-src 'nonce-${nonce}'; img-src ${webview.cspSource} data:;">
<style nonce="${nonce}">
  html, body { height: 100%; margin: 0; padding: 0; }
  body { display: flex; flex-direction: column; color: var(--vscode-foreground); font-family: var(--vscode-font-family); font-size: var(--vscode-font-size); }
  #toolbar { display: flex; align-items: center; gap: 6px; padding: 4px 8px; border-bottom: 1px solid var(--vscode-panel-border); flex-wrap: wrap; }
  #dot { width: 8px; height: 8px; border-radius: 50%; background: gray; }
  select, button { color: var(--vscode-foreground); background: var(--vscode-dropdown-background); border: 1px solid var(--vscode-dropdown-border); padding: 1px 6px; font: inherit; }
  button { cursor: pointer; }
  button:disabled { opacity: .4; cursor: default; }
  #host { max-width: 160px; }
  #notice { opacity: .8; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 1; }
  #surface { flex: 1; overflow: auto; display: flex; }
  #stage { position: relative; margin: auto; }
  canvas { display: block; }
  #highlight { position: absolute; border: 2px solid var(--vscode-focusBorder); display: none; box-sizing: border-box; cursor: move; }
  #highlight i { position: absolute; width: 9px; height: 9px; background: var(--vscode-focusBorder); border: 1px solid var(--vscode-editor-background); box-sizing: border-box; }
  #highlight .e { right: -6px; top: calc(50% - 4px); cursor: ew-resize; }
  #highlight .s { bottom: -6px; left: calc(50% - 4px); cursor: ns-resize; }
  #highlight .se { right: -6px; bottom: -6px; cursor: nwse-resize; }
  #ghost { position: absolute; border: 1px dashed var(--vscode-focusBorder); background: color-mix(in srgb, var(--vscode-focusBorder) 15%, transparent); pointer-events: none; display: none; box-sizing: border-box; }
  #highlight span { position: absolute; left: -2px; top: -18px; background: var(--vscode-focusBorder); color: var(--vscode-button-foreground); font-size: 11px; padding: 0 4px; white-space: nowrap; }
  #placeholder { margin: auto; padding: 16px; text-align: center; opacity: .8; white-space: pre-wrap; }
  #placeholder a, #error a { color: var(--vscode-textLink-foreground); cursor: pointer; }
  #error { display: none; border-top: 1px solid var(--vscode-panel-border); padding: 6px 8px; white-space: pre-wrap; max-height: 30%; overflow: auto; color: var(--vscode-errorForeground); }
  #error a { margin-left: 8px; }
  .ctrl canvas { cursor: pointer; }
  .armed canvas { cursor: crosshair; }
</style>
</head>
<body>
  <div id="toolbar">
    <span id="dot"></span><span id="status">Starting…</span>
    <select id="host" title="Application that hosts the preview" hidden></select>
    <select id="zoom" title="Zoom (Ctrl+Wheel)">
      ${option('fit', 'Fit', zoom)}${zooms.map(z => option(String(z), `${z * 100}%`, zoom)).join('')}
    </select>
    <select id="theme" title="Theme variant injected into the preview">
      ${option('None', 'Theme', theme)}${option('Light', 'Light', theme)}${option('Dark', 'Dark', theme)}
    </select>
    <select id="size" title="Form factor: preview the design at a device size">${sizes}</select>
    <button id="rotate" title="Rotate the device size (portrait / landscape)" disabled>⇄</button>
    <button id="restart" title="Restart the previewer">↻</button>
    <button id="build" title="Build the application (the preview restarts with the new build)">Build</button>
    <button id="log" title="Show the log">Log</button>
    <span id="notice"></span>
  </div>
  <div id="surface">
    <div id="placeholder">Starting the Avalonia previewer…</div>
    <div id="stage" hidden><canvas id="canvas"></canvas><div id="highlight" title="Drag to move, drag a handle to resize, Esc to deselect"><span></span><i class="e"></i><i class="s"></i><i class="se"></i></div><div id="ghost"></div></div>
  </div>
  <div id="error"></div>
<script nonce="${nonce}">
(function () {
  const vscode = acquireVsCodeApi();
  const $ = id => document.getElementById(id);
  const canvas = $('canvas'), stage = $('stage'), surface = $('surface'), placeholder = $('placeholder');
  const ctx = canvas.getContext('2d');
  const formFactors = ${JSON.stringify(formFactors.map(f => f.size ?? null))};
  const zooms = ${JSON.stringify(zooms)};
  let logical = null;      // size of the content in Avalonia units
  let fit = $('zoom').value === 'fit';
  let zoom = fit ? 1 : Number($('zoom').value);   // logical unit -> CSS pixel
  let rotated = false;
  let noticeTimer = 0;

  const statusText = { starting: 'Starting…', building: 'Building…', live: 'Live', error: 'XAML error', needsBuild: 'Build required', unavailable: 'Unavailable', stopped: 'Stopped' };
  const statusColor = { starting: 'goldenrod', building: 'goldenrod', live: 'limegreen', error: 'orangered', needsBuild: 'goldenrod', unavailable: 'orangered', stopped: 'gray' };

  function designSize() {
    const size = formFactors[Number($('size').value)];
    return size && rotated ? { width: size.height, height: size.width } : size;
  }

  function sendOptions() {
    vscode.postMessage({ type: 'options', zoom, theme: $('theme').value, size: designSize(), devicePixelRatio: window.devicePixelRatio });
  }

  // "Fit" shrinks the design to the panel (never enlarges it).
  function updateFit() {
    if (!fit || !logical) return;
    const w = surface.clientWidth - 16, h = surface.clientHeight - 16;
    if (w <= 0 || h <= 0) return;
    const z = Math.max(0.1, Math.min(1, Math.floor(Math.min(w / logical.width, h / logical.height) * 100) / 100));
    if (Math.abs(z - zoom) >= 0.015) { zoom = z; sendOptions(); }
  }

  function layout() {
    if (typeof showSelection === 'function' && selection) showSelection();
    if (!logical) return;
    canvas.style.width = (logical.width * zoom) + 'px';
    canvas.style.height = (logical.height * zoom) + 'px';
  }

  function setZoom(value) {
    // A zoom level that is not in the list (Ctrl+Wheel) gets its own, temporary entry.
    const select = $('zoom');
    const custom = select.querySelector('option[data-custom]');
    if (custom) custom.remove();
    fit = value === 'fit';
    if (!fit) {
      zoom = Number(value);
      if (!zooms.includes(zoom)) {
        const o = document.createElement('option');
        o.value = String(zoom); o.textContent = Math.round(zoom * 100) + '%'; o.dataset.custom = '1';
        select.appendChild(o);
      }
    }
    select.value = String(value);
    if (fit) updateFit(); else sendOptions();
    layout();
  }

  function setSize(index, rotate) {
    $('size').value = String(index);
    rotated = !!rotate && !!formFactors[index];
    $('rotate').disabled = !formFactors[index];
    sendOptions();
  }

  window.addEventListener('message', e => {
    const m = e.data;
    if (m.type === 'frame') {
      const bytes = Uint8ClampedArray.from(atob(m.data), c => c.charCodeAt(0));
      if (canvas.width !== m.width || canvas.height !== m.height) { canvas.width = m.width; canvas.height = m.height; }
      ctx.putImageData(new ImageData(bytes, m.width, m.height), 0, 0);
      logical = { width: m.width / m.scale, height: m.height / m.scale };
      placeholder.hidden = true; stage.hidden = false;
      layout(); updateFit();
    } else if (m.type === 'status') {
      $('status').textContent = statusText[m.status] || m.status;
      $('dot').style.background = statusColor[m.status] || 'gray';
      const error = $('error');
      if (m.status === 'error') {
        error.textContent = (m.line !== undefined ? 'Line ' + (m.line + 1) + ': ' : '') + (m.message || '');
        if (m.line !== undefined) {
          const link = document.createElement('a');
          link.textContent = 'Go to line ' + (m.line + 1);
          link.onclick = () => vscode.postMessage({ type: 'goto', line: m.line, character: m.character || 0 });
          error.appendChild(link);
        }
        error.style.display = 'block';
      } else if (m.status === 'live') {
        error.style.display = 'none';
      } else if (m.message) {
        if (m.status === 'stopped') { error.textContent = m.message; error.style.display = 'block'; }
        else { placeholder.textContent = m.message; placeholder.hidden = false; stage.hidden = true; error.style.display = 'none'; }
      }
    } else if (m.type === 'html') {
      // HTML method: the designer host serves the preview; it is shown in the browser.
      placeholder.textContent = 'The preview is served by the designer host (HTML method):\\n';
      const link = document.createElement('a');
      link.textContent = m.url;
      link.onclick = () => vscode.postMessage({ type: 'open', url: m.url });
      placeholder.appendChild(link);
      placeholder.hidden = false; stage.hidden = true;
    } else if (m.type === 'hosts') {
      const select = $('host');
      select.textContent = '';
      for (const item of m.items) {
        const o = document.createElement('option');
        o.value = item.path; o.textContent = item.name; o.selected = item.current;
        select.appendChild(o);
      }
      select.hidden = m.items.length < 2;
    } else if (m.type === 'set') {
      // The toolbar, driven from outside (the avaloniavs.previewOptions command).
      if (m.theme !== undefined) { $('theme').value = m.theme; }
      if (m.size !== undefined) { setSize(Number(m.size), m.rotate); } else if (m.theme !== undefined) { sendOptions(); }
      if (m.zoom !== undefined) { setZoom(m.zoom); }
      if (m.host !== undefined) { vscode.postMessage({ type: 'host', path: m.host }); }
    } else if (m.type === 'arm') {
      armed = true;
      document.body.classList.add('armed');
      $('notice').textContent = 'Click where to put ' + m.label + ' (Esc cancels)';
      clearTimeout(noticeTimer);
    } else if (m.type === 'highlight') {
      // The selected element: its frame stays, with handles, until Esc or another edit of the document.
      selection = { x: m.x, y: m.y, width: m.width, height: m.height, label: m.label || '', line: m.line, character: m.character };
      showSelection();
    } else if (m.type === 'deselect') {
      selection = null;
      showSelection();
    } else if (m.type === 'reselect') {
      showSelection();
    } else if (m.type === 'notice') {
      $('notice').textContent = m.text;
      clearTimeout(noticeTimer);
      noticeTimer = setTimeout(() => $('notice').textContent = '', 6000);
    } else if (m.type === 'clear') {
      logical = null; stage.hidden = true; placeholder.hidden = false; placeholder.textContent = 'Starting the Avalonia previewer…';
      $('error').style.display = 'none';
    }
  });

  $('zoom').onchange = () => setZoom($('zoom').value === 'fit' ? 'fit' : Number($('zoom').value));
  $('theme').onchange = sendOptions;
  $('size').onchange = () => setSize(Number($('size').value), rotated);
  $('rotate').onclick = () => setSize(Number($('size').value), !rotated);
  $('host').onchange = () => vscode.postMessage({ type: 'host', path: $('host').value });
  $('restart').onclick = () => vscode.postMessage({ type: 'restart' });
  $('build').onclick = () => vscode.postMessage({ type: 'build' });
  $('log').onclick = () => vscode.postMessage({ type: 'log' });
  new ResizeObserver(updateFit).observe(surface);

  // ---- input: CSS pixels on the canvas -> Avalonia units
  function point(e) {
    const r = canvas.getBoundingClientRect();
    return { x: (e.clientX - r.left) / zoom, y: (e.clientY - r.top) / zoom };
  }
  function modifiers(e) {
    const m = [];
    if (e.altKey) m.push('Alt'); if (e.ctrlKey) m.push('Control'); if (e.shiftKey) m.push('Shift'); if (e.metaKey) m.push('Windows');
    if (e.buttons & 1) m.push('LeftMouseButton'); if (e.buttons & 2) m.push('RightMouseButton'); if (e.buttons & 4) m.push('MiddleMouseButton');
    return m;
  }
  const buttons = ['Left', 'Middle', 'Right'];
  let picking = false, lastMove = 0, armed = false, placing = false;

  // ---- the selected element: move it by dragging its frame, resize it by dragging a handle
  let selection = null;   // { x, y, width, height (Avalonia units), label, line, character }
  let drag = null;        // { mode: 'move' | 'e' | 's' | 'se', startX, startY (client), moved }
  const box = $('highlight'), ghost = $('ghost');
  function place(element, r) {
    element.style.left = (r.x * zoom) + 'px'; element.style.top = (r.y * zoom) + 'px';
    element.style.width = Math.max(2, r.width * zoom) + 'px'; element.style.height = Math.max(2, r.height * zoom) + 'px';
  }
  function showSelection() {
    ghost.style.display = 'none';
    if (!selection) { box.style.display = 'none'; return; }
    place(box, selection);
    box.firstElementChild.textContent = selection.label;
    box.style.display = 'block';
  }
  function dragged(e, drag) {
    const dx = (e.clientX - drag.startX) / zoom, dy = (e.clientY - drag.startY) / zoom;
    if (drag.mode === 'move') return { x: selection.x + dx, y: selection.y + dy, width: selection.width, height: selection.height, dx, dy };
    return {
      x: selection.x, y: selection.y, dx, dy,
      width: drag.mode === 's' ? selection.width : Math.max(1, selection.width + dx),
      height: drag.mode === 'e' ? selection.height : Math.max(1, selection.height + dy),
    };
  }
  box.addEventListener('mousedown', e => {
    if (e.button !== 0 || !selection) return;
    if (armed) { const p = point(e); disarm(false); vscode.postMessage({ type: 'place', x: p.x, y: p.y }); e.preventDefault(); return; }
    if (e.ctrlKey || e.metaKey) {
      // Ctrl+Click selects what is under the mouse, also inside the current selection.
      const p = point(e);
      vscode.postMessage({ type: 'pick', x: p.x, y: p.y });
      e.preventDefault();
      return;
    }
    const handle = e.target.tagName === 'I' ? e.target.className : 'move';
    drag = { mode: handle, startX: e.clientX, startY: e.clientY, moved: false };
    e.preventDefault();
  });
  window.addEventListener('mousemove', e => {
    if (!drag || !selection) return;
    if (!drag.moved && Math.abs(e.clientX - drag.startX) + Math.abs(e.clientY - drag.startY) < 4) return;
    drag.moved = true;
    place(ghost, dragged(e, drag));
    ghost.style.display = 'block';
  });
  window.addEventListener('mouseup', e => {
    if (!drag || !selection) return;
    const current = drag;
    drag = null;
    ghost.style.display = 'none';
    if (!current.moved) {
      // A plain click on the selected element goes to the application, as if the frame were not there.
      if (current.mode === 'move') { input('down', e, { button: 'Left' }); input('up', e, { button: 'Left' }); }
      return;
    }
    const r = dragged(e, current);
    const target = { line: selection.line, character: selection.character };
    box.style.display = 'none';
    if (current.mode === 'move') {
      const drop = point(e);
      vscode.postMessage(Object.assign({ type: 'move', dx: r.dx, dy: r.dy, dropX: drop.x, dropY: drop.y, expectX: r.x + r.width / 2, expectY: r.y + r.height / 2 }, target));
    } else {
      vscode.postMessage(Object.assign({
        type: 'resize', expectX: r.x + Math.min(r.width, 8) / 2, expectY: r.y + Math.min(r.height, 8) / 2,
        width: current.mode === 's' ? undefined : r.width, height: current.mode === 'e' ? undefined : r.height,
      }, target));
    }
  });
  function disarm(tell) {
    if (!armed) return;
    armed = false;
    document.body.classList.remove('armed');
    $('notice').textContent = '';
    if (tell) vscode.postMessage({ type: 'disarm' });
  }
  window.addEventListener('keydown', e => {
    if (e.key !== 'Escape') return;
    disarm(true);
    if (drag) { drag = null; showSelection(); } else if (selection) { selection = null; showSelection(); }
  });
  function input(kind, e, extra) {
    vscode.postMessage({ type: 'input', event: Object.assign({ kind, modifiers: modifiers(e) }, point(e), extra || {}) });
  }
  canvas.addEventListener('mousemove', e => {
    document.body.classList.toggle('ctrl', e.ctrlKey || e.metaKey);
    const now = Date.now();
    if (now - lastMove < 30) return;   // don't flood the server
    lastMove = now;
    input('move', e);
  });
  canvas.addEventListener('mousedown', e => {
    if (armed && e.button === 0) {
      // A control from the toolbox is waiting: this click says where it goes (the application does not see it).
      const p = point(e);
      disarm(false);
      placing = true;
      vscode.postMessage({ type: 'place', x: p.x, y: p.y });
      e.preventDefault();
      return;
    }
    if (e.button === 0 && (e.ctrlKey || e.metaKey)) {
      // Ctrl+Click goes to the element's markup instead of clicking it.
      picking = true;
      const p = point(e);
      vscode.postMessage({ type: 'pick', x: p.x, y: p.y });
      e.preventDefault();
      return;
    }
    input('down', e, { button: buttons[e.button] || 'Left' });
  });
  canvas.addEventListener('mouseup', e => {
    if (picking && e.button === 0) { picking = false; return; }
    if (placing && e.button === 0) { placing = false; return; }
    input('up', e, { button: buttons[e.button] || 'Left' });
  });
  // Ctrl+Wheel zooms (anywhere in the preview area); a plain wheel over the design scrolls its content.
  surface.addEventListener('wheel', e => {
    if (e.ctrlKey || e.metaKey) {
      e.preventDefault();
      const next = Math.max(0.1, Math.min(8, Math.round(zoom * (e.deltaY < 0 ? 1.1 : 1 / 1.1) * 100) / 100));
      if (next !== zoom) setZoom(next);
      return;
    }
    if (e.target !== canvas) return;
    input('wheel', e, { deltaX: -e.deltaX / 100, deltaY: -e.deltaY / 100 });
    e.preventDefault();
  }, { passive: false });
  canvas.addEventListener('contextmenu', e => e.preventDefault());

  vscode.postMessage({ type: 'ready', devicePixelRatio: window.devicePixelRatio, zoom });
})();
</script>
</body>
</html>`;
}
