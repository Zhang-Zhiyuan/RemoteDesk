const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const script = new vm.Script(fs.readFileSync(path.join(__dirname, '../src/RemoteDesk.Codex/images.js'), 'utf8'));
const png = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=';
const tick = () => new Promise(resolve => setImmediate(resolve));
const ref = (itemId, threadId = 'a') => ({label:'附图', params:{threadId, turnId:'turn', itemId, index:0}});

// Drive visibility, network completion and image decode in independent orders.
function panel(observer = true) {
    const requests = [], writes = [], observers = [];
    class Element {
        constructor(tag) {
            this.tagName = tag;
            this.children = [];
            this.classList = {toggle: (_, active) => { this.actual = active; }};
        }
        get isConnected() { return this === root || Boolean(this.parentElement?.isConnected); }
        get firstElementChild() { return this.children[0]; }
        get lastElementChild() { return this.children.at(-1); }
        get src() { return this.source; }
        set src(value) { this.source = value; writes.push(value); }
        removeAttribute(name) { if (name === 'src') delete this.source; }
        get textContent() { return this.text || ''; }
        set textContent(value) { this.replaceChildren(); this.text = value; }
        append(...nodes) { for (const node of nodes) { node.parentElement = this; this.children.push(node); } }
        replaceChildren(...nodes) {
            for (const node of this.children) node.parentElement = null;
            this.children = [];
            this.text = '';
            this.append(...nodes);
        }
        after(node) { this.parentElement.append(node); }
        replaceWith(next) {
            const siblings = this.parentElement.children;
            siblings[siblings.indexOf(this)] = next;
            next.parentElement = this.parentElement;
            this.parentElement = null;
        }
        remove() {
            const siblings = this.parentElement.children;
            siblings.splice(siblings.indexOf(this),1);
            this.parentElement = null;
        }
        contains(node) { return node === this || this.children.some(child => child.contains(node)); }
        showModal() { assert.ok(!this.open); this.open = true; }
        close() { this.open = false; }
    }
    class Observer {
        constructor(fn) { this.callback = fn; this.targets = new Set(); observers.push(this); }
        observe(card) { this.targets.add(card); }
        unobserve(card) { this.targets.delete(card); }
        disconnect() { this.targets.clear(); }
        send(cards, isIntersecting) {
            this.callback(cards.map(target => ({target,isIntersecting})),this);
        }
    }
    const root = new Element('div'), body = new Element('div'), canvas = new Element('div');
    const elements = {transcript:root, preview:new Element('dialog'), original:new Element('img'),
        scaleImage:new Element('button'), imageTitle:new Element('strong')};
    root.append(body, elements.preview);
    elements.preview.append(canvas);
    canvas.append(elements.original);
    const ctx = vm.createContext({
        atob, queueMicrotask, closed:false, current:{id:'a'}, el:key => elements[key],
        document:{createElement:tag => new Element(tag)}, IntersectionObserver:observer ? Observer : undefined,
        rpc(method,params) {
            assert.equal(method,'thread/images/read');
            return new Promise((resolve,reject) => requests.push({params,resolve,reject}));
        }
    }, {codeGeneration:{strings:false, wasm:false}});
    script.runInContext(ctx);
    return {ctx, body, canvas, elements, requests, writes, observers,
        render(...sources) { ctx.renderImages(body,sources); return Array.from(body.gallery?.children || []); },
        show(...cards) { observers.at(-1).send(cards,true); },
        hide(...cards) { observers.at(-1).send(cards,false); }};
}

test('scrolling a long history does not fetch queued images that left the viewport', async () => {
    const p = panel();
    const cards = p.render(...Array.from({length:100},(_,i) => ref(String(i))));
    assert.equal(p.requests.length,0);
    p.show(...cards.slice(0,5));
    assert.equal(p.requests.length,2);
    p.hide(...cards.slice(0,5));
    p.show(cards[99]);
    p.requests[0].resolve({url:png});
    await tick();
    assert.equal(p.requests[2].params.itemId,'99');
    p.show(cards[3]);
    p.requests[1].resolve({url:png});
    await tick();
    assert.equal(p.requests[3].params.itemId,'3');
});

test('switching threads releases both slots, late replies cannot steal the new limit', async () => {
    const p = panel();
    const old = p.render(ref('u'),ref('v'));
    p.show(...old);
    const observer = p.observers[0];
    p.ctx.resetImages();
    p.ctx.current = {id:'b'};
    const cards = p.render(ref('u','b'),ref('v','b'),ref('w','b'));
    observer.send(old,true);
    p.show(...cards);
    assert.deepEqual(p.requests.map(req=>req.params.threadId),['a','a','b','b']);
    p.requests[0].resolve({url:png});
    p.requests[1].reject(Error('late'));
    await tick();
    assert.equal(p.requests.length,4);
    assert.deepEqual(p.writes,[]);
    p.requests[2].resolve({result:png.split(',')[1]});
    await tick();
    assert.equal(p.requests.length,5);
    assert.deepEqual(p.writes,[png]);
});

test('refresh preserves unchanged cards and ignores superseded image replies', async () => {
    const p = panel();
    const initial = p.render(ref('u'),ref('v'));
    p.show(...initial);
    const next = p.render(ref('u'),ref('w'));
    assert.equal(initial[0],next[0]);
    assert.notEqual(initial[1],next[1]);
    p.show(next[1]);
    assert.equal(p.requests.length,3);
    p.requests[2].resolve({url:png});
    p.requests[1].resolve({url:png});
    p.requests[0].resolve({url:png});
    await tick();
    assert.deepEqual(p.writes,[png,png]);
    assert.equal(p.render(ref('u'))[0],initial[0]);
    assert.equal(p.render().length,0);
});

test('live user attachments survive deferred history refreshes without duplicate downloads', () => {
    const p = panel();
    function attachment(part) {
        return p.ctx.itemContent({type:'userMessage',id:'u',content:[{type:'image',...part}]},'a','turn').images[0];
    }
    const inline = attachment({url:png});
    const deferred = attachment({imageRef:{turnId:'turn',itemId:'u',index:0,sourceKey:'first'}});
    const [card] = p.render(inline);
    p.show(card);
    card.firstElementChild.onload();
    card.onclick();
    assert.equal(p.render(deferred)[0],card);
    assert.equal(p.render(inline)[0],card);
    assert.equal(p.render(deferred)[0],card);
    assert.equal(p.render(inline)[0],card);
    assert.equal(p.elements.preview.open,true);
    assert.deepEqual(p.requests,[]);
    const changed = attachment({imageRef:{turnId:'turn',itemId:'u',index:0,sourceKey:'second'}});
    const [next] = p.render(changed);
    assert.notEqual(next,card);
    p.show(next);
    assert.equal(p.requests[0].params.sourceKey,'second');
});

test('an invalid response and a decode failure both allow a single manual retry', async () => {
    const p = panel();
    const [card] = p.render(ref('u'));
    p.show(card);
    p.requests[0].resolve({url:'file:///never-read.png'});
    await tick();
    assert.equal(card.disabled,false);
    assert.equal(p.writes.length,0);
    card.onclick();
    assert.equal(card.disabled,true);
    p.requests[1].resolve({url:png});
    await tick();
    const broken = card.firstElementChild;
    broken.onerror();
    assert.equal(card.disabled,false);
    card.onclick();
    p.requests[2].resolve({url:png});
    await tick();
    const image = card.firstElementChild;
    image.onload();
    assert.equal(card.disabled,false);
    assert.equal(p.requests.length,3);
    assert.equal(card.firstElementChild,image);
});

test('opening a different preview resets zoom and scroll, replacing its card closes it', () => {
    const p = panel(false);
    const cards = p.render({url:png,label:'A'},{url:png,label:'B'});
    for (const card of cards) card.firstElementChild.onload();
    cards[0].onclick();
    p.ctx.imageScale(true);
    p.canvas.scrollTop = 80;
    p.canvas.scrollLeft = 30;
    p.ctx.closeImage();
    cards[1].onclick();
    assert.equal(p.elements.original.actual,false);
    assert.equal(p.canvas.scrollTop + p.canvas.scrollLeft,0);
    assert.match(p.elements.imageTitle.textContent,/B/);
    p.render({url:png,label:'A'});
    assert.equal(p.elements.preview.open,false);
    assert.equal(p.elements.original.src,undefined);
});

test('large inline images wait for visibility and stale observer entries never reload them', () => {
    const p = panel();
    const bytes = 'iVBORw0KGgoA' + 'A'.repeat(512 * 1024);
    const url = p.ctx.rasterUrl(bytes);
    const cards = p.render(...Array.from({length:40},()=>({url,label:'截图'})));
    assert.deepEqual(p.writes,[]);
    p.show(cards[39],cards[39]);
    assert.deepEqual(p.writes,[url]);
    assert.deepEqual(p.requests,[]);
    assert.equal(p.ctx.rasterUrl(bytes.repeat(17)),'');
});

test('disconnect stops pending and queued reads while preserving loaded previews', async () => {
    const p = panel();
    const cards = p.render({url:png,label:'本地'}, ref('u'),ref('v'),ref('w'),ref('x'));
    p.show(...cards.slice(0,4));
    cards[0].firstElementChild.onload();
    p.ctx.closed = true;
    p.ctx.disconnectImages();
    p.show(cards[4]);
    for (const call of p.requests) call.resolve({url:png});
    await tick();
    assert.equal(p.requests.length,2);
    assert.deepEqual(p.writes,[png]);
    for (const card of cards.slice(1)) {
        assert.equal(card.disabled,true);
        assert.match(card.textContent,/断开/);
    }
    cards[0].onclick();
    assert.equal(p.elements.preview.open,true);
    p.ctx.resetImages();
    assert.equal(p.elements.preview.open,false);
});

test('oversized and unsupported images do not retry or block other reads', async () => {
    const p = panel(false);
    const cards = p.render(ref('u'),ref('v'),ref('w'));
    await tick();
    p.requests[0].reject({code:-32090});
    p.requests[1].reject({code:-32601});
    await tick();
    assert.match(cards[0].textContent,/过大/);
    assert.match(cards[1].textContent,/升级/);
    assert.ok(cards[0].disabled && cards[1].disabled);
    p.requests[2].resolve({url:'https://example.test/ignored',result:png.split(',')[1]});
    await tick();
    assert.deepEqual(p.writes,[png]);
});

test('tool images use the original mixed-content index, malformed items stay harmless', () => {
    const p = panel();
    const imageRef = {turnId:'turn',itemId:'task',index:1};
    const tool = {type:'dynamicToolCall',id:'task',contentItems:[
        {type:'inputText',text:'caption'},{type:'inputImage',imageRef}]};
    const {images} = p.ctx.itemContent(tool,'a','turn');
    assert.deepEqual({...images[0].params},{threadId:'a',...imageRef});
    assert.equal(p.ctx.itemContent({type:'userMessage',content:[null,{type:'text',text:'ok'}]}).text,'ok');
    assert.equal(p.ctx.itemContent({type:'userMessage',content:{}}).images.length,0);
});
