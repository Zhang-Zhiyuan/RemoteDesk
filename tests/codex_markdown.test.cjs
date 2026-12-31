const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const scripts = ['markdown-it.min.js', 'images.js', 'markdown.js'].map(name =>
    new vm.Script(fs.readFileSync(path.join(__dirname, '../src/RemoteDesk.Codex', name), 'utf8'), {filename:name}));

// Only model the node operations used by the renderer. Record every src write,
// including temporary nodes that disappear before the first paint.
function panel(android = false, extra = {}) {
    const sources = [], copies = [];
    const textNode = value => ({nodeType:3, textContent:String(value), appendData(delta){this.textContent += delta;}});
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
        get isConnected() { return this === body || !!this.parentElement?.isConnected; }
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
        querySelectorAll(selector) {
            assert.equal(selector, 'code[data-language]');
            return this.all('code').filter(code => code.dataset.language);
        }
    }
    const document = {
        createElement: tag => new Element(tag),
        createDocumentFragment: () => new Element('#fragment'),
        createTextNode: textNode
    };
    const navigator = {clipboard:{async writeText(text) { copies.push(text); }}};
    const ctx = vm.createContext({document, atob, URL, navigator, setTimeout(){}, clearTimeout(){}, ...extra},
        {codeGeneration:{strings:false, wasm:false}});
    vm.runInContext('this.window = this; this.self = this;', ctx);
    if (android) ctx.RemoteCodex = {};
    for (const script of scripts) script.runInContext(ctx);
    const body = new Element('div');
    return {body, sources, copies, document, ctx, itemContent:ctx.itemContent, render:text => ctx.renderMarkdown(body, text)};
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

test('Android and desktop format Chinese bold punctuation without changing the copied source or literal code', () => {
    for (const android of [true,false]) {
        const {body,render} = panel(android);
        const prefix = '**结论：**可以使用**「预览」**功能。';
        const source = prefix + '\n\n**注意：**Codex 的 **结果（测试）**不变。\n\n' +
            '\\*\\*原文：\\*\\*保留 `**代码：**原文`\n\n~~~md\n' + prefix + '\n~~~';
        for (const chunk of ['**结论：','**结论：**','**结论：**可',prefix,source]) render(chunk);
        assert.deepEqual(body.all('strong').map(n => n.textContent),['结论：','「预览」','注意：','结果（测试）']);
        assert.match(body.textContent,/\*\*原文：\*\*保留/);
        assert.deepEqual(body.all('code').map(n => n.textContent),['**代码：**原文',prefix+'\n']);
        assert.equal(body.mdSource,source);
    }
});

test('an unavailable syntax observer cannot downgrade a Markdown answer containing a code block', () => {
    const {body,render}=panel(true,{el:()=>({}), Worker:class {},
        IntersectionObserver:class { constructor(){ throw Error('unsupported observer'); } }});
    render('## 验证\n\n~~~js\nconst n = 1;\n~~~\n\n**完成**');
    assert.equal(body.all('h2')[0].textContent,'验证');
    assert.equal(body.all('pre')[0].textContent,'const n = 1;\n');
    assert.equal(body.all('strong')[0].textContent,'完成');
});

test('Android retries an unavailable local parser once and formats the latest streamed text when it loads', () => {
    const {body,ctx,render,document,sources} = panel(true);
    document.head = document.createElement('head');
    document.querySelectorAll = selector => selector === '.markdown' ? [body] : [];
    const parser = ctx.markdownit;
    ctx.markdownit = undefined;
    render('## 结果');
    render('## 结果\n\n- **完成**');
    assert.equal(body.textContent,'## 结果\n\n- **完成**');
    assert.deepEqual(sources,['markdown-it.min.js']);
    ctx.markdownit = parser;
    document.head.firstElementChild.onload();
    assert.equal(body.all('h2')[0].textContent,'结果');
    assert.equal(body.all('li')[0].all('strong')[0].textContent,'完成');
    assert.equal(document.head.children.length,0);
    assert.equal(body.mdSource,'## 结果\n\n- **完成**');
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

const png = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=';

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

test('Chinese punctuation stays outside copied links while Chinese host, path and query survive', async () => {
    const {body, render, copies} = panel(true);
    const url = 'https://example.test/文档?q=测试#结论';
    const explicit = 'https://例子.测试/中文';
    render('文档：' + url + '，另见 [说明](' + explicit + ')。');
    const links = body.all('a');
    assert.deepEqual(links.map(link => link.textContent), [url, '说明']);
    for (const link of links) await link.onclick({preventDefault(){}});
    assert.deepEqual(copies, [new URL(url).href, new URL(explicit).href]);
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
    context.onmessage({data:{language:'js', source:'const text = ' + 'a'.repeat(32768)}});
    assert.equal(response.length, 0);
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

test('Android path previews handle file names safely and remain inert until tapped', () => {
    const paths = [];
    const {body, sources, render, ctx} = panel(true,{closed:false,read:value => paths.push(value)});
    vm.runInContext('requestImagePreview = read',ctx);
    render('![chart](/home/qa/plot%201.png) [图](C:\\work\\结果.jpeg) ![local](file:///tmp/a.webp) ' +
        '![none](//server/foo.png) ![bad](https://example.com/x.png) ![up](/tmp/%2e%2e/file.jpg) ' +
        '![broken](/tmp/test%ZZ.jpg) ![host](file://server/x.png) ![fake](/x.exe) ' +
        '\x60![code](/tmp/literal.gif)\x60 [![nested](/tmp/y.png)](https://example.com/)');
    assert.deepEqual(paths,[]);
    assert.deepEqual(sources,[]);
    const buttons = body.all('button');
    assert.equal(buttons.length,3,body.textContent);
    for (const button of buttons) button.onclick({isTrusted:true});
    assert.deepEqual(paths,['/home/qa/plot 1.png','C:/work/结果.jpeg','/tmp/a.webp']);
    assert.deepEqual(sources,[]);
});

test('Android relative image links are scoped to the displayed project, including cached markup', () => {
    const paths = [];
    const {body, sources, ctx} = panel(true,{closed:false,read:value => paths.push(value)});
    vm.runInContext('requestImagePreview = read',ctx);
    const md = '![图](./plots/图%201.png) [截图](<shots/my image.webp>)';
    const render = root => ctx.renderMarkdown(body,md,root);
    render('');
    assert.deepEqual(body.all('button'),[]);
    render('/home/a/实验/');
    const first = body.all('button');
    assert.equal(first.length,2);
    for (const b of first) b.onclick({isTrusted:true});
    render('D:\\other project');
    first[0].onclick({isTrusted:true});
    for (const b of body.all('button')) b.onclick({isTrusted:true});
    assert.deepEqual(paths,['/home/a/实验/plots/图 1.png','/home/a/实验/shots/my image.webp',
        'D:/other project/plots/图 1.png','D:/other project/shots/my image.webp']);
    assert.deepEqual(sources,[]);
});

test('local Markdown images preserve Windows separators before punctuation and accept plain spaces', () => {
    for (const android of [true,false]) {
        const paths = [];
        const {body,sources,ctx} = panel(android,{closed:false,read:value=>paths.push(value)});
        vm.runInContext('requestImagePreview = read',ctx);
        const md = String.raw`![生成图](C:\Users\qa\.codex\generated_images\t\ig_1.png)
![项目](.\_fig.png) [目录](<D:\Doc Files\_snap.jpg>)
![图](C:\QA Results\图 (1).png) ![图](./sub folder/result 2.webp)
[引用][img] ![已转义](C:\\Dir\\_file.png)
![标题](C:\demo\test.png "one.png")

[img]: D:\work\_screen.png`;
        ctx.renderMarkdown(body,md,String.raw`\\?\C:\Project`);
        assert.deepEqual(paths,[]);
        for (const b of body.all('button')) b.onclick({isTrusted:true});
        assert.deepEqual(paths,['C:/Users/qa/.codex/generated_images/t/ig_1.png','C:/Project/_fig.png',
            'D:/Doc Files/_snap.jpg','C:/QA Results/图 (1).png','C:/Project/sub folder/result 2.webp',
            'D:/work/_screen.png','C:/Dir/_file.png','C:/demo/test.png']);
        assert.deepEqual(sources,[]);
    }
});

test('unquoted local pictures cannot consume other links, titles, web URLs or code', () => {
    const paths = [];
    const {body,sources,ctx} = panel(false,{closed:false,read:value=>paths.push(value)});
    vm.runInContext('requestImagePreview = read',ctx);
    ctx.renderMarkdown(body,'![ok](/tmp/result plot (2).png) ![a](../a b.png) ![b](https://example.com/a b.png) ' +
        '![d](//server/share/a b.png) [title](doc.txt "sample image.png") [tail](https://example.com/foo) ' +
        '![bad](x [another](a b.png) \x60![code](/tmp/a b.png)\x60','/work');
    for (const b of body.all('button')) b.onclick({isTrusted:true});
    assert.deepEqual(paths,['/tmp/result plot (2).png','/work/a b.png']);
    assert.equal(body.all('a').at(-1).href,'https://example.com/foo');
    assert.deepEqual(sources,[]);
    assert.equal(ctx.imagePath(String.raw`\\?\C:\temp\shots\a.png`),'C:/temp/shots/a.png');
    for (const bad of [String.raw`\\?\UNC\host\share\a.png`,String.raw`\\.\C:\temp\a.png`,String.raw`\\?\C:\..\a.png`])
        assert.equal(ctx.imagePath(bad),'');
});

test('Windows path repairs preserve escaped parentheses and reject obscured parent segments', () => {
    const paths = [];
    const {body,ctx} = panel(false,{closed:false,read:value=>paths.push(value)});
    vm.runInContext('requestImagePreview = read',ctx);
    const md = String.raw`![one](./figs/fig\(1\).png) ![two](C:/Users/John/fig\(2\).png)
![three](C:\Users\John\fig\(3\).png) ![four](.\sub dir\_fig\(4\).png)
![up](C:\dir\..\_foo.png) ![up2](.\..\_fig.png)`;
    ctx.renderMarkdown(body,md,'C:/work');
    for (const b of body.all('button')) b.onclick({isTrusted:true});
    assert.deepEqual(paths,['C:/work/figs/fig(1).png','C:/Users/John/fig(2).png','C:/Users/John/fig(3).png',
        'C:/work/sub dir/_fig(4).png']);
});

test('relative preview does not turn traversal, network locations or ambiguous paths into local images', () => {
    const {ctx} = panel();
    for (const cwd of ['/work','C:\\work']) {
        for (const input of ['../a.png','x/%2E%2E/a.png','%2Fexternal.png','./../a.png','..\\a.png',
            '\\\\host\\share\\a.png','//cdn/x.png','file://host/a.png','data:image/png,a.png',
            'C:foo.jpeg','https://example.com/image.jpg','~/a.png','x.png#fragment','file.png?x=.jpeg',
            'item%00.png','a/%2Fbad.png','./C:/new.png','a.svg','a%2520b.png']) {
            assert.equal(ctx.imagePath(input,true,cwd),'',input);
        }
    }
    assert.equal(ctx.imagePath('.\\sub\\a.png',true,'C:\\work'),'C:/work/sub/a.png');
    assert.equal(ctx.imagePath('shot.png',true,'relative/base'),'');
    assert.equal(ctx.imagePath('shot.png',true,'\\\\host\\share'),'');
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

test('a long streaming fence keeps the scroller, final newline and copy action through a split closing fence', async () => {
    const {body, render, copies} = panel();
    const prefix = '# 示例\n\n~~~js\n';
    let code = 'const title = "你好";\n'.repeat(6000) + 'end';
    render(prefix + code);
    const pre = body.all('pre')[0], button = body.all('button')[0];
    pre.scrollLeft = 173;
    render(prefix + (code += '\n'));
    await button.onclick();
    assert.equal(copies[0], code);
    for (let i = 0; i < 12; i++) render(prefix + (code += 'const row' + i + ' = 42;\n'));
    render(prefix + code + '~~');
    render(prefix + code + '~~~\n\n**完成**');
    assert.equal(body.all('pre')[0], pre);
    assert.equal(pre.scrollLeft, 173);
    assert.equal(pre.textContent, code);
    assert.equal(body.all('strong')[0].textContent, '完成');
    await button.onclick();
    assert.equal(copies[1], code);
});

test('streaming and fresh parsing agree on indented fences, whitespace, CRLF and closing markers', () => {
    for (const prefix of ['~~~js\n', '  ~~~js\n', '~~~js\r\n']) {
        const live = panel(), fresh = panel();
        let text = prefix;
        for (const delta of ['    ', 'a', '\r', '\n', '\t', ' b', '\n', '~~', '~', '\n', '后续文字']) {
            text += delta;
            live.render(text);
            fresh.render('');
            fresh.render(text);
            assert.equal(live.body.textContent, fresh.body.textContent, JSON.stringify(text));
        }
    }
});

test('a large leading code block keeps copy controls without relaxing the limit for a large Markdown tail', async () => {
    const {body, render, copies} = panel();
    const prefix = '```txt\n';
    const code = '日志记录内容\n'.repeat(40000);
    render(prefix + code.slice(0, 200000));
    const pre = body.all('pre')[0];
    render(prefix + code);
    render(prefix + code + '```\n\n**完成**');
    assert.equal(body.all('pre')[0], pre);
    assert.equal(body.all('strong')[0].textContent, '完成');
    await body.all('button')[0].onclick();
    assert.equal(copies[0], code);
    const oversized = prefix + 'ok\n  ````\r\n' + '- 一行\n'.repeat(60000);
    render(oversized);
    assert.equal(body.firstElementChild.className, 'plainText');
    assert.equal(body.textContent, oversized);
});

test('an older highlighting response cannot erase streamed code or overwrite what is copied', async () => {
    let worker, observer;
    const timers = new Set();
    const {body, render, copies} = panel(false, {
        el:() => ({}), getSelection:() => null,
        setTimeout(callback){ timers.add(callback); return callback; },
        clearTimeout(callback){ timers.delete(callback); },
        Worker:class {
            constructor(){ worker = this; }
            postMessage(request){ this.source = request.source; }
        },
        IntersectionObserver:class {
            constructor(callback){ observer = this; this.callback = callback; }
            observe(target){ this.target = target; }
            unobserve(){}
            reveal(){ this.callback([{target:this.target, isIntersecting:true}]); }
        }
    });
    render('~~~js\nconst');
    observer.reveal();
    assert.equal(worker.source, 'const');
    render('~~~js\nconst n');
    render('~~~js\nconst n =');
    render('~~~js\nconst n = 1;');
    observer.reveal();
    worker.onmessage({data:[['keyword','const']]});
    assert.equal(body.all('code')[0].textContent, 'const n = 1;');
    assert.equal(worker.source, 'const');
    assert.equal(timers.size, 1);
    const [resume] = timers;
    timers.clear();
    resume();
    observer.reveal();
    assert.equal(worker.source, 'const n = 1;');
    worker.onmessage({data:[['keyword','const'],['',' n = 1;']]});
    assert.equal(body.all('code')[0].all('span')[0].textContent, 'const');
    render('~~~js\nconst n = 1;\n');
    await body.all('button')[0].onclick();
    assert.deepEqual(copies, ['const n = 1;\n']);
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
