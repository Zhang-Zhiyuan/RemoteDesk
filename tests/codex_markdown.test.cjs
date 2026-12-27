const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const scripts = ['markdown-it.min.js', 'images.js', 'markdown.js'].map(name =>
    new vm.Script(fs.readFileSync(path.join(__dirname, '../src/RemoteDesk.Codex', name), 'utf8'), {filename:name}));

// Only model the node operations used by the renderer. Record every src write,
// including temporary nodes that disappear before the first paint.
function panel(android = false) {
    const sources = [], copies = [];
    const textNode = value => ({nodeType:3, textContent:String(value)});
    class Element {
        constructor(tag) {
            this.tagName = tag.toUpperCase();
            this.nodeType = tag === '#fragment' ? 11 : 1;
            this.childNodes = [];
            this.dataset = {};
            this.className = '';
            this.classList = {
                add: (...names) => { this.className = [this.className, ...names].filter(Boolean).join(' '); },
                contains: name => this.className.split(/\s+/).includes(name)
            };
        }
        get children() { return this.childNodes.filter(node => node.nodeType === 1); }
        get lastChild() { return this.childNodes.at(-1) || null; }
        get firstElementChild() { return this.children[0] || null; }
        get lastElementChild() { return this.children.at(-1) || null; }
        get textContent() { return this.childNodes.map(node => node.textContent).join(''); }
        set textContent(value) { this.replaceChildren(...(value ? [String(value)] : [])); }
        set src(value) { sources.push(value); this.source = value; }
        get src() { return this.source; }
        setAttribute(key, value) { this[key === 'class' ? 'className' : key] = String(value); }
        getAttribute(key) { return this[key === 'class' ? 'className' : key] ?? null; }
        appendChild(node) { this.append(node); return node; }
        append(...nodes) {
            for (let node of nodes) {
                if (typeof node === 'string') node = textNode(node);
                if (node.nodeType === 11) this.append(...node.childNodes.splice(0));
                else {
                    node.parentElement = this;
                    this.childNodes.push(node);
                }
            }
        }
        replaceChildren(...nodes) {
            for (const node of this.childNodes) node.parentElement = null;
            this.childNodes = [];
            this.append(...nodes);
        }
        remove() {
            if (!this.parentElement) return;
            const siblings = this.parentElement.childNodes;
            siblings.splice(siblings.indexOf(this), 1);
            this.parentElement = null;
        }
        after(node) {
            const siblings = this.parentElement.childNodes;
            node.parentElement = this.parentElement;
            siblings.splice(siblings.indexOf(this) + 1, 0, node);
        }
        all(tag) {
            return this.children.flatMap(child => [
                ...(child.tagName === tag.toUpperCase() ? [child] : []), ...child.all(tag)
            ]);
        }
    }
    const document = {
        createElement: tag => new Element(tag),
        createDocumentFragment: () => new Element('#fragment'),
        createTextNode: textNode
    };
    const navigator = {clipboard:{async writeText(text) { copies.push(text); }}};
    const ctx = vm.createContext({document, atob, URL, navigator, setTimeout(){}, clearTimeout(){}},
        {codeGeneration:{strings:false, wasm:false}});
    vm.runInContext('this.window = this; this.self = this;', ctx);
    if (android) ctx.RemoteCodex = {};
    for (const script of scripts) script.runInContext(ctx);
    const body = new Element('div');
    return {body, sources, copies, document, itemContent:ctx.itemContent, render:text => ctx.renderMarkdown(body, text)};
}

test('Codex headings, emphasis, quotes and ordered and unordered lists preserve structure', () => {
    const {body, render} = panel();
    render('# 进度\n\n> **注意** 先保存\n\n3. 构建\n4. 测试\n\n- Windows\n- Linux');
    assert.equal(body.all('h1')[0].textContent, '进度');
    assert.equal(body.all('blockquote')[0].all('strong')[0].textContent, '注意');
    assert.equal(body.all('ol')[0].start, 3);
    assert.deepEqual(body.all('ol')[0].all('li').map(li => li.textContent), ['构建', '测试']);
    assert.deepEqual(body.all('ul')[0].all('li').map(li => li.textContent), ['Windows', 'Linux']);
});

test('task checkboxes are read-only and a table keeps headers and inline formatting', () => {
    const {body, render} = panel();
    render('- [x] 已验证\n- [ ] 待发布\n\n| 设备 | 进度 |\n| --- | ---: |\n| A | **通过** |');
    const boxes = body.all('input');
    assert.deepEqual(boxes.map(box => [box.type, box.disabled, !!box.checked]),
        [['checkbox', true, true], ['checkbox', true, false]]);
    const table = body.all('table')[0];
    assert.deepEqual(table.all('th').map(cell => cell.textContent), ['设备', '进度']);
    assert.equal(table.all('td')[1].all('strong')[0].textContent, '通过');
});

const png = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2ZkAAAAASUVORK5CYII=';

test('inline and fenced code preserve literal Markdown, indentation, markup and image syntax', async () => {
    const {body, sources, copies, render, itemContent} = panel();
    const inline = 'a < b && **原文**';
    const literal = '  <b>&amp;</b>\n\n![sample](' + png + ')\n';
    const message = {type:'agentMessage', text:'示例 `' + inline + '`\n\n```md\n' + literal + '```'};
    const history = itemContent(message, 'thread', 'turn');
    assert.equal(history.images.length, 0);
    render(history.text);
    assert.equal(body.all('code')[0].textContent, inline);
    assert.equal(body.all('pre')[0].all('code')[0].textContent, literal);
    assert.deepEqual(sources, []);
    assert.equal(body.all('b').length, 0);
    await body.all('button')[0].onclick();
    assert.deepEqual(copies, [literal]);
});

test('raw HTML and scripts stay visible as text and cannot create active elements', () => {
    const {body, sources, render} = panel();
    const raw = '<script>throw Error("unexpected")</script>\n<img src="https://example.test/beacon" onerror="bad()">';
    render(raw);
    assert.ok(body.textContent.includes('<script>throw Error("unexpected")</script>'));
    assert.ok(body.textContent.includes('onerror="bad()"'));
    assert.equal(body.all('script').length + body.all('img').length, 0);
    assert.deepEqual(sources, []);
});

test('only explicit HTTP(S) destinations produce links with isolated targets', () => {
    const {body, render} = panel();
    const allowed = ['https://example.test/a?q=1&x=2', 'http://example.test/b'];
    const blocked = ['javascript:alert(1)', 'JaVaScRiPt:bad', 'java&#x73;cript:bad',
        'file:///tmp/note', 'data:text/html,hello', '//example.test/path', '/relative', 'https://foo:bar@example.test/path'];
    render([...allowed, ...blocked].map((url, i) => '[链接' + i + '](' + url + ')').join(' '));
    const links = body.all('a');
    assert.deepEqual(links.map(a => a.href), allowed);
    for (const link of links) {
        assert.equal(link.target, '_blank');
        assert.match(link.rel, /\bnoopener\b/);
        assert.match(link.rel, /\bnoreferrer\b/);
    }
});

test('Android copies a link on demand without navigating away from the panel', async () => {
    const {body, render, copies} = panel(true);
    const url = 'https://example.test/help';
    render('[帮助](' + url + ')');
    assert.deepEqual(copies, []);
    let prevented = false;
    await body.all('a')[0].onclick({preventDefault(){ prevented = true; }});
    assert.ok(prevented);
    assert.deepEqual(copies, [url]);
});

test('a Markdown file name does not turn into an external site', () => {
    const {body, render} = panel();
    render('Review README.md and https://example.org/changes');
    assert.deepEqual(body.all('a').map(a => a.href), ['https://example.org/changes']);
});

test('the offline syntax worker preserves code without interpreting HTML or unknown language names', () => {
    const context = vm.createContext({}, {codeGeneration:{strings:false, wasm:false}});
    context.self = context;
    let response;
    context.postMessage = result => { response = result; };
    const source = name => fs.readFileSync(path.join(__dirname,'../src/RemoteDesk.Codex',name),'utf8');
    context.importScripts = name => {
        assert.equal(name,'prism.min.js');
        vm.runInContext(source(name),context);
    };
    vm.runInContext(source('syntax-worker.js'),context);
    for (const [language, code] of [
        ['py','if ready:\n    print("你好")\n'],
        ['ts','const ready: boolean = true;'],
        ['c#','string name = "demo";'],
        ['ps1','Write-Output "ok"'],
        ['diff','-old\n+new\n'],
        ['yaml','name: value'],
        ['html','<img src="http://example.org/unsafe" onerror="bad()">']
    ]) {
        context.onmessage({data:{language,source:code}});
        assert.equal(response.map(part => part[1]).join(''),code);
        assert.ok(response.some(part => part[0]));
    }
    for (const language of ['__proto__','constructor','unknown','extend']) {
        context.onmessage({data:{language,source:'example'}});
        assert.equal(response.length,0);
    }
});

test('remote and local image paths display alt text without loading, only embedded raster data renders', () => {
    const {body, sources, render} = panel();
    render('![远端照片](https://example.test/private.png) ![本地照片](file:///tmp/test.png) ' +
        '![矢量](data:image/svg+xml;base64,PHN2Zy8+) ![结果](' + png + ')');
    assert.match(body.textContent, /远端照片/);
    assert.match(body.textContent, /本地照片/);
    assert.deepEqual(sources, [png]);
    assert.equal(body.all('img')[0].src, png);
});

test('stream updates replace incomplete text and repeated history does not accumulate duplicates', () => {
    const {body, render} = panel();
    render('**正在');
    render('**已完成**');
    const previous = body.firstElementChild;
    render('**已完成**');
    assert.equal(body.firstElementChild, previous);
    assert.equal(body.all('strong').length, 1);
    assert.equal(body.textContent, '已完成');
    render('');
    assert.equal(body.textContent, '');
    assert.equal(body.all('strong').length, 0);
});

test('streaming preserves a leading table and its scroll position while replacing only the tail', () => {
    const {body, render} = panel();
    const prefix = '| 名称 | 状态 |\n| --- | --- |\n| 测试 | 成功 |\n\n';
    render(prefix + '旧段落\n\n另一个旧段落');
    const table = body.all('table')[0];
    table.parentElement.scrollLeft = 38;
    render(prefix + '**完成**');
    assert.equal(body.all('table')[0], table);
    assert.equal(table.parentElement.scrollLeft, 38);
    assert.equal(body.children.length, 2);
    assert.doesNotMatch(body.textContent, /旧段落/);
    assert.equal(body.all('strong')[0].textContent, '完成');
});

test('reference definitions above an otherwise unchanged list update and clear its links', () => {
    const {body, render} = panel();
    const list = '- [文档][doc]';
    render('[doc]: https://example.test/v1\n\n' + list);
    assert.equal(body.all('a')[0].href, 'https://example.test/v1');
    render('[doc]: https://example.test/v2\n\n' + list);
    assert.equal(body.all('a')[0].href, 'https://example.test/v2');
    render(list);
    assert.equal(body.all('a').length, 0);
    assert.equal(body.all('li')[0].textContent, '[文档][doc]');
});

test('a failed render falls back to intact text without breaking later messages', () => {
    const {body, document, render} = panel();
    const create = document.createElement;
    document.createElement = tag => {
        if (tag === 'strong') throw Error('simulated unsupported element');
        return create(tag);
    };
    const message = '# 标题\n\n**原文**';
    render(message);
    assert.equal(body.textContent, message);
    assert.equal(body.all('h1').length, 0);
    document.createElement = create;
    render('**已恢复**');
    assert.equal(body.all('strong')[0].textContent, '已恢复');
});
