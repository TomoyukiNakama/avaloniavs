import * as vscode from 'vscode';
import { LanguageClient } from 'vscode-languageclient/node';

export interface ToolboxItem { name: string; fullName: string; category: string }

/** What a dragged toolbox item carries: the full name of the control's type. */
export const controlMimeType = 'application/vnd.avaloniavs.control';
type Node = { category: string; items: ToolboxItem[] } | ToolboxItem;

/**
 * The "Avalonia Toolbox" view: the controls the application can use (its own and those of its packages), by
 * category. Clicking one inserts it at the caret of the XAML editor.
 */
export class Toolbox implements vscode.TreeDataProvider<Node> {
    private readonly changed = new vscode.EventEmitter<void>();
    readonly onDidChangeTreeData = this.changed.event;
    private groups: { category: string; items: ToolboxItem[] }[] = [];
    private uri: string | undefined;
    private loadedFor: string | undefined;

    static register(context: vscode.ExtensionContext, withClient: () => Promise<LanguageClient | undefined>): Toolbox {
        const toolbox = new Toolbox(withClient);
        // Items can be dragged into the XAML editor (see the drop provider in extension.ts).
        const view = vscode.window.createTreeView('avaloniavs.toolbox', {
            treeDataProvider: toolbox,
            dragAndDropController: {
                dragMimeTypes: [controlMimeType, 'text/plain'],
                dropMimeTypes: [],
                handleDrag(source: readonly Node[], data: vscode.DataTransfer): void {
                    const item = source.find(n => !('items' in n)) as ToolboxItem | undefined;
                    if (item) {
                        data.set(controlMimeType, new vscode.DataTransferItem(item.fullName));
                        data.set('text/plain', new vscode.DataTransferItem(`<${item.name} />`));
                    }
                },
            },
        });
        const track = (editor: vscode.TextEditor | undefined): void => {
            if (editor?.document.languageId === 'axaml') {
                void vscode.commands.executeCommand('setContext', 'avaloniavs.hasXaml', true);
                toolbox.setDocument(editor.document.uri.toString());
            }
        };
        track(vscode.window.activeTextEditor);
        context.subscriptions.push(
            view,
            vscode.window.onDidChangeActiveTextEditor(track),
            // The controls of the application itself appear after it has been built.
            vscode.workspace.onDidSaveTextDocument(d => { if (d.languageId === 'csharp') { toolbox.refresh(); } }),
            vscode.commands.registerCommand('avaloniavs.refreshToolbox', () => toolbox.refresh()),
        );
        return toolbox;
    }

    private constructor(private readonly withClient: () => Promise<LanguageClient | undefined>) {
    }

    private setDocument(uri: string): void {
        this.uri = uri;
        if (this.loadedFor === undefined) {
            this.refresh();
        }
    }

    refresh(): void {
        this.loadedFor = undefined;
        this.changed.fire();
    }

    /** The items for the current document (also used by tests). */
    async load(): Promise<ToolboxItem[]> {
        const client = await this.withClient();
        if (!client || !this.uri) {
            return [];
        }
        const items = await client.sendRequest<ToolboxItem[]>('avalonia/toolbox', { uri: this.uri }) ?? [];
        const byCategory = new Map<string, ToolboxItem[]>();
        for (const item of items) {
            byCategory.set(item.category, [...(byCategory.get(item.category) ?? []), item]);
        }
        this.groups = [...byCategory].map(([category, list]) => ({ category, items: list }));
        this.loadedFor = this.uri;
        return items;
    }

    async getChildren(element?: Node): Promise<Node[]> {
        if (element) {
            return 'items' in element ? element.items : [];
        }
        if (this.loadedFor !== this.uri || this.loadedFor === undefined) {
            await this.load();
        }
        return this.groups;
    }

    getTreeItem(element: Node): vscode.TreeItem {
        if ('items' in element) {
            const group = new vscode.TreeItem(element.category, vscode.TreeItemCollapsibleState.Collapsed);
            group.description = String(element.items.length);
            return group;
        }
        const item = new vscode.TreeItem(element.name);
        item.tooltip = `${element.fullName}\nClick to insert at the caret, drag into the editor, or use "Place in Preview"`;
        item.contextValue = 'control';
        item.iconPath = new vscode.ThemeIcon('symbol-class');
        item.command = { command: 'avaloniavs.insertControl', title: 'Insert', arguments: [element.fullName] };
        return item;
    }
}
