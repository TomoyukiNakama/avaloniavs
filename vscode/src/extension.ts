import * as fs from 'fs';
import * as vscode from 'vscode';
import { LanguageClient, LanguageClientOptions, ServerOptions, State, WorkspaceEdit as LspWorkspaceEdit } from 'vscode-languageclient/node';
import { registerNewItem } from './newItem';
import { PreviewPanel } from './preview';
import { controlMimeType, Toolbox } from './toolbox';
import { registerColorSchemes } from './colorScheme';

let client: LanguageClient | undefined;

/** The settings the language server uses (see ServerSettings in src/AvaloniaVs.Server). */
function serverSettings(): Record<string, unknown> {
    const config = vscode.workspace.getConfiguration('avaloniavs');
    return {
        diagnostics: config.get<boolean>('diagnostics.enabled', true),
        styleIndicators: config.get<boolean>('styleIndicators.enabled', true),
        fpsLimit: config.get<number>('preview.fpsLimit', 0),
        shadowCopy: config.get<boolean>('preview.shadowCopy', true),
        autoBuild: config.get<boolean>('preview.autoBuild', true),
        shadowCopyFolder: config.get<string>('preview.shadowCopyFolder', ''),
        designerHook: config.get<boolean>('preview.designerHook', true),
        themeTags: config.get<string>('preview.themeTags', 'Window,UserControl'),
        lightThemeStyle: config.get<string>('preview.lightThemeStyle', ''),
        darkThemeStyle: config.get<string>('preview.darkThemeStyle', ''),
        // Links inside a document (the "S" style indicators) go through this command.
        revealCommand: 'avaloniavs.reveal',
        // The semantic token types "xamlElement", "xamlProperty"... are declared in package.json.
        xamlTokenTypes: true,
    };
}

export async function activate(context: vscode.ExtensionContext): Promise<unknown> {
    registerNewItem(context);

    const config = vscode.workspace.getConfiguration('avaloniavs');
    const serverDll = config.get<string>('server.path') || context.asAbsolutePath('server/AvaloniaVs.Server.dll');
    if (!fs.existsSync(serverDll)) {
        void vscode.window.showErrorMessage(`Avalonia XAML: the language server was not found at ${serverDll}.`);
        return undefined;
    }

    const serverOptions: ServerOptions = {
        command: config.get<string>('dotnet.path') || 'dotnet',
        args: [serverDll],
    };
    const clientOptions: LanguageClientOptions = {
        documentSelector: [{ scheme: 'file', language: 'axaml' }],
        initializationOptions: serverSettings(),
        synchronize: {
            // Project changes decide which application hosts a document.
            fileEvents: vscode.workspace.createFileSystemWatcher('**/*.csproj'),
        },
    };
    client = new LanguageClient('avaloniavs', 'Avalonia XAML', serverOptions, clientOptions);
    const started = client.start();
    context.subscriptions.push({ dispose: () => void client?.stop() });

    const withClient = async (): Promise<LanguageClient | undefined> => {
        await started;
        return client && client.state === State.Running ? client : undefined;
    };

    PreviewPanel.register(context, withClient);
    registerColorSchemes(context, withClient);
    const toolbox = Toolbox.register(context, withClient);

    context.subscriptions.push(
        vscode.workspace.onDidChangeConfiguration(async e => {
            if (e.affectsConfiguration('avaloniavs')) {
                void (await withClient())?.sendNotification('avalonia/configuration', serverSettings());
            }
        }),
        vscode.commands.registerCommand('avaloniavs.showLog', () => client?.outputChannel.show()),
        // A toolbox item dropped into the editor: the element is inserted at that position, with its namespace.
        vscode.languages.registerDocumentDropEditProvider({ language: 'axaml' }, {
            async provideDocumentDropEdits(document, position, dataTransfer) {
                const type = await dataTransfer.get(controlMimeType)?.asString();
                const running = await withClient();
                if (!type || !running) {
                    return undefined;
                }
                const edit = await running.sendRequest<LspWorkspaceEdit | null>('avalonia/insertElement', {
                    textDocument: { uri: document.uri.toString() },
                    position: running.code2ProtocolConverter.asPosition(position),
                    type,
                });
                if (!edit) {
                    return undefined; // inside a tag: the plain text of the item is dropped instead
                }
                const drop = new vscode.DocumentDropEdit('');
                drop.additionalEdit = await running.protocol2CodeConverter.asWorkspaceEdit(edit);
                return drop;
            },
        }),
        vscode.commands.registerCommand('avaloniavs.reveal', async (uri: string, line: number, character: number) => {
            const position = new vscode.Position(line, character);
            const target = vscode.Uri.parse(uri);
            const shown = vscode.window.visibleTextEditors.find(e => e.document.uri.toString() === target.toString());
            const editor = await vscode.window.showTextDocument(target, { viewColumn: shown?.viewColumn, selection: new vscode.Range(position, position) });
            editor.revealRange(new vscode.Range(position, position), vscode.TextEditorRevealType.InCenterIfOutsideViewport);
        }),
        // With a type name (from the toolbox): inserts that control; without: asks which one.
        vscode.commands.registerCommand('avaloniavs.insertControl', async (type?: string) => {
            const editor = vscode.window.activeTextEditor?.document.languageId === 'axaml' ? vscode.window.activeTextEditor
                : vscode.window.visibleTextEditors.find(e => e.document.languageId === 'axaml');
            const running = await withClient();
            if (!editor || !running) {
                void vscode.window.showInformationMessage('Avalonia: open an .axaml file to insert a control into.');
                return;
            }
            const uri = editor.document.uri.toString();
            let label = type?.substring(type.lastIndexOf('.') + 1);
            if (typeof type !== 'string') {
                const items = await running.sendRequest<{ name: string; fullName: string; category: string }[]>('avalonia/toolbox', { uri });
                if (!items || items.length === 0) {
                    void vscode.window.showInformationMessage('Avalonia: no controls found. Build the project first.');
                    return;
                }
                const picked = await vscode.window.showQuickPick(
                    items.map(i => ({ label: i.name, description: i.category, fullName: i.fullName })),
                    { placeHolder: 'Control to insert at the caret', matchOnDescription: true });
                if (!picked) {
                    return;
                }
                type = picked.fullName;
                label = picked.label;
            }
            const edit = await running.sendRequest<LspWorkspaceEdit | null>('avalonia/insertElement', {
                textDocument: { uri },
                position: running.code2ProtocolConverter.asPosition(editor.selection.active),
                type,
            });
            if (!edit) {
                void vscode.window.showInformationMessage(`Avalonia: put the caret between elements to insert ${label}.`);
                return;
            }
            await vscode.workspace.applyEdit(await running.protocol2CodeConverter.asWorkspaceEdit(edit));
            await vscode.window.showTextDocument(editor.document, editor.viewColumn);
        }),
    );

    // For tests.
    return { toolbox };
}

export async function deactivate(): Promise<void> {
    await client?.stop();
}
