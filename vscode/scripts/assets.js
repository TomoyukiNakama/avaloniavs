// Generates the extension's snippets and item templates from the Visual Studio extension's files, so that both
// editors offer the same ones:
//   ../src/AvaloniaVs.Vsix/Templates/Snippets/{Xaml,CSharp}/*.snippet  ->  snippets/{axaml,csharp}.json
//   ../src/AvaloniaVs.Vsix/Templates/ItemTemplates/*                   ->  templates/* and templates/templates.json
const fs = require('fs');
const path = require('path');

const root = path.join(__dirname, '..');
const source = path.join(root, '..', 'src', 'AvaloniaVs.Vsix', 'Templates');

const decode = text => text.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&amp;/g, '&');
const tag = (xml, name) => {
    const m = new RegExp(`<${name}(?:\\s[^>]*)?>([\\s\\S]*?)</${name}>`).exec(xml);
    return m ? decode(m[1].trim()) : undefined;
};

/** A Visual Studio .snippet file as a VS Code snippet: $id$ -> ${n:default}, $end$ -> $0. */
function convertSnippet(xml) {
    const literals = [];
    for (const m of xml.matchAll(/<(?:Literal|Object)(?:\s[^>]*)?>([\s\S]*?)<\/(?:Literal|Object)>/g)) {
        literals.push({ id: tag(m[1], 'ID'), value: tag(m[1], 'Default') ?? '' });
    }
    const code = /<Code[^>]*>\s*<!\[CDATA\[([\s\S]*?)\]\]>\s*<\/Code>/.exec(xml);
    if (!code) throw new Error('No <Code> in snippet');
    const numbers = new Map();
    const body = code[1].replace(/\\/g, '\\\\').replace(/\$(\w*)\$|\$|\}/g, (all, id) => {
        if (all === '}') return '\\}';
        if (id === undefined) return '\\$';
        if (id === '') return '\\$';          // "$$" is a literal dollar sign
        if (id === 'end') return '$0';
        if (id === 'selected') return '$TM_SELECTED_TEXT';
        const literal = literals.find(l => l.id === id);
        if (!literal) return '\\$' + id + '\\$';
        if (numbers.has(id)) return '$' + numbers.get(id);
        numbers.set(id, numbers.size + 1);
        return '${' + numbers.get(id) + ':' + literal.value.replace(/[\\$}]/g, '\\$&') + '}';
    });
    return { title: tag(xml, 'Title'), prefix: tag(xml, 'Shortcut'), description: tag(xml, 'Description'), body: body.replace(/\r\n/g, '\n').split('\n') };
}

function snippets(folder, target) {
    const result = {};
    for (const file of fs.readdirSync(path.join(source, 'Snippets', folder)).filter(f => f.endsWith('.snippet')).sort()) {
        const s = convertSnippet(fs.readFileSync(path.join(source, 'Snippets', folder, file), 'utf8'));
        result[s.title] = { prefix: s.prefix, description: s.description, body: s.body };
    }
    fs.mkdirSync(path.join(root, 'snippets'), { recursive: true });
    fs.writeFileSync(path.join(root, 'snippets', target), JSON.stringify(result, null, 2) + '\n');
    return Object.keys(result).length;
}

function templates() {
    const out = path.join(root, 'templates');
    fs.rmSync(out, { recursive: true, force: true });
    fs.mkdirSync(out, { recursive: true });
    const manifest = [];
    for (const dir of fs.readdirSync(path.join(source, 'ItemTemplates')).sort()) {
        const from = path.join(source, 'ItemTemplates', dir);
        const definition = fs.readdirSync(from).find(f => f.endsWith('.vstemplate'));
        if (!definition) continue;
        const xml = fs.readFileSync(path.join(from, definition), 'utf8');
        const files = [];
        for (const m of xml.matchAll(/<ProjectItem[^>]*TargetFileName="([^"]+)"[^>]*>([^<]+)<\/ProjectItem>/g)) {
            fs.mkdirSync(path.join(out, dir), { recursive: true });
            fs.copyFileSync(path.join(from, m[2].trim()), path.join(out, dir, m[2].trim()));
            files.push({ source: `${dir}/${m[2].trim()}`, target: decode(m[1]) });
        }
        manifest.push({
            id: dir,
            name: tag(xml, 'Name'),
            description: tag(xml, 'Description'),
            defaultName: (tag(xml, 'DefaultName') || 'Item1').replace(/\..*$/, ''),
            order: Number(tag(xml, 'SortOrder') || 100),
            files,
        });
    }
    manifest.sort((a, b) => a.order - b.order);
    fs.writeFileSync(path.join(out, 'templates.json'), JSON.stringify(manifest, null, 2) + '\n');
    return manifest.length;
}

console.log(`snippets: ${snippets('Xaml', 'axaml.json')} XAML, ${snippets('CSharp', 'csharp.json')} C#; item templates: ${templates()}`);
