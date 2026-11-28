import * as vscode from 'vscode';
import { LanguageClient } from 'vscode-languageclient/node';

/**
 * Colour schemes for XAML (setting avaloniavs.colorScheme). The language server classifies every token of a
 * document ("xamlElement", "xamlProperty", "xamlEvent"...) and knows the colours of each scheme; applying one means
 * writing those colours as rules for the axaml language into editor.semanticTokenColorCustomizations. Rules of other
 * languages and other settings in there are left alone, and "editor" removes ours again.
 */
const key = (tokenType: string): string => `${tokenType}:axaml`;

function isDark(): boolean {
    const kind = vscode.window.activeColorTheme.kind;
    return kind === vscode.ColorThemeKind.Dark || kind === vscode.ColorThemeKind.HighContrast;
}

/** The rules a scheme needs, or {} for "editor". */
export async function schemeRules(client: LanguageClient, scheme: string): Promise<Record<string, string>> {
    const colors = await client.sendRequest<Record<string, string>>('avalonia/colorScheme', { scheme, dark: isDark() }) ?? {};
    return Object.fromEntries(Object.entries(colors).map(([type, color]) => [key(type), color]));
}

/** Writes the scheme's rules to the user settings; returns the rules now in effect for XAML. */
export async function applyScheme(client: LanguageClient): Promise<Record<string, string>> {
    const scheme = vscode.workspace.getConfiguration('avaloniavs').get<string>('colorScheme', 'editor');
    const wanted = await schemeRules(client, scheme);
    const editor = vscode.workspace.getConfiguration('editor');
    const current = editor.inspect<{ rules?: Record<string, unknown>; [other: string]: unknown }>('semanticTokenColorCustomizations')?.globalValue ?? {};
    const rules: Record<string, unknown> = { ...(current.rules ?? {}) };
    const ours = Object.keys(rules).filter(k => /^xaml\w+:axaml$/.test(k));
    const unchanged = ours.length === Object.keys(wanted).length && ours.every(k => rules[k] === wanted[k]);
    if (unchanged) {
        return wanted;
    }
    for (const k of ours) {
        delete rules[k];
    }
    Object.assign(rules, wanted);
    const next: Record<string, unknown> = { ...current, rules };
    if (Object.keys(rules).length === 0) {
        delete next.rules;
    }
    await editor.update('semanticTokenColorCustomizations', Object.keys(next).length === 0 ? undefined : next, vscode.ConfigurationTarget.Global);
    return wanted;
}

export function registerColorSchemes(context: vscode.ExtensionContext, withClient: () => Promise<LanguageClient | undefined>): void {
    const apply = async (): Promise<void> => {
        const client = await withClient();
        if (client) {
            await applyScheme(client);
        }
    };
    void apply();
    context.subscriptions.push(
        vscode.workspace.onDidChangeConfiguration(e => { if (e.affectsConfiguration('avaloniavs.colorScheme')) { void apply(); } }),
        // The schemes have colours for dark and for light themes.
        vscode.window.onDidChangeActiveColorTheme(() => void apply()),
        vscode.commands.registerCommand('avaloniavs.selectColorScheme', async () => {
            const current = vscode.workspace.getConfiguration('avaloniavs').get<string>('colorScheme', 'editor');
            const picked = await vscode.window.showQuickPick([
                { label: 'Editor theme', description: 'the colours of the editor theme', value: 'editor' },
                { label: 'Avalonia', description: 'elements, properties, attached properties, events and directives each in their own colour', value: 'avalonia' },
                { label: 'Classic XAML', description: 'the colours of the XAML editor of Visual Studio', value: 'classic' },
            ].map(i => ({ ...i, picked: i.value === current })), { placeHolder: 'Colour scheme for XAML documents' });
            if (picked) {
                await vscode.workspace.getConfiguration('avaloniavs').update('colorScheme', picked.value, vscode.ConfigurationTarget.Global);
            }
        }),
    );
}
