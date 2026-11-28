import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';

interface Template { id: string; name: string; description: string; defaultName: string; files: { source: string; target: string }[] }

/** The nearest project file above a directory, and the namespace new code in that directory gets. */
export function namespaceFor(directory: string): { project?: string; namespace: string } {
    const identifier = (text: string): string => text.replace(/[^\p{L}\p{N}_.]/gu, '_').replace(/(^|\.)(\d)/g, '$1_$2');
    for (let dir = directory; ; dir = path.dirname(dir)) {
        let project: string | undefined;
        try {
            project = fs.readdirSync(dir).find(f => f.toLowerCase().endsWith('.csproj'));
        } catch {
            // unreadable directory: keep going up
        }
        if (project) {
            const text = fs.readFileSync(path.join(dir, project), 'utf8');
            const root = /<RootNamespace>\s*([^<\s]+)\s*<\/RootNamespace>/i.exec(text)?.[1] ?? identifier(path.basename(project, path.extname(project)));
            const relative = path.relative(dir, directory).split(/[\\/]/).filter(p => p.length > 0).map(identifier);
            return { project: path.join(dir, project), namespace: [root, ...relative].join('.') };
        }
        if (path.dirname(dir) === dir) {
            return { namespace: identifier(path.basename(directory)) || 'App' };
        }
    }
}

/** Writes the files of an item template; returns the created paths. Throws when one of them exists. */
export function createItem(templatesDir: string, template: Template, directory: string, name: string): string[] {
    const { namespace } = namespaceFor(directory);
    const substitute = (text: string): string => text
        .replace(/\$rootnamespace\$/g, namespace)
        .replace(/\$safeitemrootname\$|\$safeitemname\$|\$fileinputname\$|\$itemname\$/g, name);
    const targets = template.files.map(f => ({ from: path.join(templatesDir, f.source), to: path.join(directory, substitute(f.target)) }));
    const existing = targets.find(t => fs.existsSync(t.to));
    if (existing) {
        throw new Error(`${path.basename(existing.to)} already exists.`);
    }
    fs.mkdirSync(directory, { recursive: true });
    for (const t of targets) {
        fs.writeFileSync(t.to, substitute(fs.readFileSync(t.from, 'utf8')));
    }
    return targets.map(t => t.to);
}

export function loadTemplates(templatesDir: string): Template[] {
    return JSON.parse(fs.readFileSync(path.join(templatesDir, 'templates.json'), 'utf8')) as Template[];
}

/** "Avalonia: New Item…": Window, UserControl, TemplatedControl, Styles, ResourceDictionary, converters. */
export function registerNewItem(context: vscode.ExtensionContext): void {
    const templatesDir = context.asAbsolutePath('templates');
    context.subscriptions.push(vscode.commands.registerCommand('avaloniavs.newItem', async (target?: vscode.Uri, options?: { template?: string; name?: string }) => {
        // From the explorer: the folder (or the folder of the file) that was right-clicked; otherwise next to the active file.
        let directory: string | undefined;
        const uri = target ?? vscode.window.activeTextEditor?.document.uri;
        if (uri?.scheme === 'file') {
            directory = fs.statSync(uri.fsPath).isDirectory() ? uri.fsPath : path.dirname(uri.fsPath);
        } else {
            directory = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
        }
        if (!directory) {
            void vscode.window.showInformationMessage('Avalonia: open a folder to add an item to.');
            return undefined;
        }

        const templates = loadTemplates(templatesDir);
        let template = options?.template ? templates.find(t => t.id === options.template) : undefined;
        if (!template) {
            const picked = await vscode.window.showQuickPick(
                templates.map(t => ({ label: t.name, detail: t.description, template: t })),
                { placeHolder: `New Avalonia item in ${path.basename(directory)}` });
            template = picked?.template;
        }
        if (!template) {
            return undefined;
        }

        const chosen = template;
        const taken = (name: string): boolean => chosen.files.some(f => fs.existsSync(path.join(directory as string, f.target.replace(/\$fileinputname\$/g, name))));
        let suggestion = chosen.defaultName;
        for (let n = 1; taken(suggestion); n++) {
            suggestion = chosen.defaultName.replace(/\d+$/, '') + n;
        }
        const name = options?.name ?? await vscode.window.showInputBox({
            prompt: `${chosen.name}: name`,
            value: suggestion,
            validateInput: value => !/^[\p{L}_][\p{L}\p{N}_]*$/u.test(value) ? 'A C# identifier is required (letters, digits, underscore).'
                : taken(value) ? 'A file with this name already exists.' : undefined,
        });
        if (!name) {
            return undefined;
        }

        try {
            const created = createItem(templatesDir, chosen, directory, name);
            const first = created.find(f => f.endsWith('.axaml')) ?? created[0];
            await vscode.window.showTextDocument(vscode.Uri.file(first));
            return created;
        } catch (e) {
            void vscode.window.showErrorMessage(`Avalonia: ${(e as Error).message}`);
            return undefined;
        }
    }));
}
