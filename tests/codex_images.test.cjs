const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const script = new vm.Script(fs.readFileSync(path.join(__dirname, '../src/RemoteDesk.Codex/images.js'), 'utf8'));
const png = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=';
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

test('reconnecting resumes visible cards without letting a late read overwrite the new one', async () => {
    const p = panel();
    const cards = p.render(ref('a'),ref('b'),ref('c'),ref('d'));
    p.show(...cards);
    p.requests[0].resolve({url:png});
    await tick();
    const loaded = cards[0].firstElementChild;
    loaded.onload();
    p.ctx.closed = true;
    p.ctx.disconnectImages();
    p.ctx.closed = false;
    p.ctx.resumeImages();
    p.show(...cards);
    assert.equal(p.requests.length,5);
    p.requests[1].reject(Error('stale'));
    p.requests[2].resolve({url:png});
    await tick();
    assert.equal(p.requests.length,5);
    assert.deepEqual(p.writes,[png]);
    assert.equal(cards[0].firstElementChild,loaded);
    p.requests[3].resolve({url:png});
    await tick();
    assert.equal(p.requests.length,6);
    assert.deepEqual(p.writes,[png,png]);
});

test('scrolling during a connection outage defers newly visible pictures until the transport resumes', async () => {
    const p = panel();
    const cards = p.render(ref('a'));
    p.ctx.disconnectImages();
    p.show(...cards);
    await tick();
    assert.equal(p.requests.length,0);
    p.ctx.resumeImages();
    p.show(...cards);
    assert.equal(p.requests.length,1);
    p.requests[0].resolve({url:png});
    await tick();
    assert.deepEqual(p.writes,[png]);
});

test('attachment headers bound size before decoding JPEG, PNG and WebP', async () => {
    const p = panel();
    function size(bytes) {
        return Array.from(p.ctx.uploadDimensions(Uint8Array.from(bytes).buffer));
    }
    assert.deepEqual(size(Buffer.from(png.split(',')[1],'base64')),[1,1]);
    assert.deepEqual(size([255,216,255,224,0,4,1,2,255,194,0,17,8,1,0,0,100,...Array(12).fill(0)]), [100,256]);
    const webp = Buffer.alloc(30);
    webp.write('RIFF'); webp.write('WEBPVP8X',8);
    webp.writeUIntLE(799,24,3); webp.writeUIntLE(599,27,3);
    assert.deepEqual(size(webp),[800,600]);
    assert.equal(p.ctx.uploadDimensions(new ArrayBuffer(0)),null);
    assert.equal(p.ctx.uploadDimensions(new ArrayBuffer(512)),null);
    await assert.rejects(p.ctx.encodeUpload({size:16 * 1024 * 1024+1}), /16 MB/);
    p.ctx.uploadData = async () => {
        const bytes = Uint8Array.from(Buffer.from(png.split(',')[1],'base64'));
        new DataView(bytes.buffer).setUint32(16,0x7fffffff);
        return bytes.buffer;
    };
    await assert.rejects(p.ctx.encodeUpload({size:128}), /分辨率过大/);
});

function attachmentPanel() {
    const p = panel(), events = {};
    p.ctx.controls = () => {};
    p.ctx.document.addEventListener = (key, handler) => { events[key] = handler; };
    for (const id of ['attach','pickImages','pendingImages','uploadNote','chat','compose']) {
        p.elements[id]=p.ctx.document.createElement('div');
    }
    const proto = Object.getPrototypeOf(p.elements.attach);
    proto.setAttribute = () => {};
    p.ctx.encodeUpload = async file => ({url:file.url,width:1,height:1});
    const a = vm.runInContext('attachments',p.ctx);
    a.init(); a.lock(false);
    return {p,events,a};
}

test('attachment selection does not submit, enforces the four-image limit, and preserves text and draft order', async () => {
    const {p,events,a} = attachmentPanel();
    const file = {url:png, name:'private.png',path:'/private.png'};
    const paste = n => p.elements.compose.onpaste({clipboardData:{files:Array(n).fill(file)},preventDefault(){}});
    paste(2);
    assert.equal(a.busy, true);
    await tick();
    assert.equal(a.count,2);
    const draft = a.snapshot();
    a.clear(); assert.equal(a.count,0);
    a.restore(draft);
    events.drop({dataTransfer:{files:[file,file]},preventDefault(){}});
    await tick();
    assert.equal(a.count,4);
    assert.equal(p.elements.attach.disabled,true);
    paste(1);
    assert.match(p.elements.uploadNote.textContent,/最多附 4 张/);
    assert.equal(a.count,4);
    const expected = {type:'image',url:png};
    assert.deepEqual(JSON.parse(JSON.stringify(a.input('',draft))),[expected,expected]);
    assert.deepEqual(JSON.parse(JSON.stringify(a.input(' 缩进\n',draft))),
        [{type:'text',text:' 缩进\n',text_elements:[]},expected,expected]);
    p.elements.pendingImages.children[1].children[1].onclick();
    assert.equal(a.count,3);
    assert.equal(p.requests.length,0);
    a.clear();
    a.lock(true);
    paste(1); await tick(); assert.equal(a.count,0);
    a.lock(false);
    paste(1); a.restore(); await tick(); assert.equal(a.count,0);
});

test('quick pastes and drops share one ordered encoder queue and report excess selections', async () => {
    const {p,events,a} = attachmentPanel();
    const encodes = [];
    p.ctx.encodeUpload = file => new Promise(resolve => encodes.push({file,resolve}));
    const paste = (...files) => p.elements.compose.onpaste({clipboardData:{files},preventDefault(){}});
    paste('one');
    paste('two');
    events.drop({dataTransfer:{files:['three','four']},preventDefault(){}});
    paste('extra');
    for (const [i,name] of ['one','two','three','four'].entries()) {
        assert.equal(a.busy,true);
        assert.equal(encodes.length,i+1);
        assert.equal(encodes[i].file,name);
        encodes[i].resolve({url:name});
        await tick();
    }
    assert.equal(a.busy,false);
    assert.equal(encodes.length,4);
    assert.deepEqual(Array.from(a.snapshot(),f => f.url), ['one','two','three','four']);
    assert.match(p.elements.uploadNote.textContent,/最多附 4 张/);
});

test('abandoning an upload discards queued files without affecting the next draft', async () => {
    const {p,a} = attachmentPanel();
    const encodes = [];
    p.ctx.encodeUpload = file => new Promise(resolve => encodes.push({file,resolve}));
    const paste = (...files) => p.elements.compose.onpaste({clipboardData:{files},preventDefault(){}});
    paste('old');
    paste('also old');
    a.restore();
    paste('new');
    encodes[0].resolve({url:'old'});
    await tick();
    assert.equal(a.busy,true);
    assert.equal(a.count,0);
    encodes[1].resolve({url:'new'});
    await tick();
    assert.deepEqual(encodes.map(e => e.file),['old','new']);
    assert.deepEqual(Array.from(a.snapshot(),f => f.url),['new']);
    assert.equal(a.busy,false);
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

test('the same image survives path-only history before and after lazy decoding', () => {
    for (const decoded of [false,true]) for (const item of [
        (path, data) => ({type:'imageGeneration',savedPath:path,result:data}),
        (path, data) => ({type:'imageView',path,url:data}),
        (path, data) => ({type:'userMessage',content:[{type:'text',text:'a'},{type:'localImage',path,url:data}]})
    ]) {
        const p = panel();
        const slot = (path,data) => p.ctx.itemContent({id:'i',...item(path,data)},'a','turn').images[0];
        const [card] = p.render(slot('/one/same.png',png));
        if (decoded) {
            p.show(card);
            card.firstElementChild.onload();
            card.onclick();
        }
        assert.equal(p.render(slot('/one/same.png'))[0],card);
        if (!decoded) p.show(card);
        assert.equal(card.firstElementChild.src,png);
        assert.equal(Boolean(p.elements.preview.open),decoded);
        assert.notEqual(p.render(slot('/other/same.png'))[0],card);
        assert.ok(!p.elements.preview.open);
        assert.deepEqual(p.requests,[]);
    }
});

test('Windows drive spellings preserve the original pixels without equating different filenames', () => {
    const p = panel();
    const slot = (path,result) => p.ctx.itemContent({id:'g',type:'imageGeneration',savedPath:path,result},'a','t').images[0];
    const [card] = p.render(slot('C:\\work\\Chart A.png',png));
    for (const path of ['/C:/work/Chart A.png','file:///C:/work/Chart%20A.png','c:/work/Chart A.png'])
        assert.equal(p.render(slot(path))[0],card);
    p.show(card);
    assert.equal(card.firstElementChild.src,png);
    assert.notEqual(p.render(slot('/C:/work/chart A.png'))[0],card);
});

function desktopPanel() {
    const p = panel(), reads = [], live = new Set();
    for (const id of ['filePreview','fileDevice','filePath','hostName','fileCancel','fileRead','fileStatus'])
        p.elements[id] = p.ctx.document.createElement('div');
    p.elements.hostName.textContent = 'Test desktop';
    p.ctx.AbortController = AbortController;
    p.ctx.URL = {
        createObjectURL(blob) {
            assert.equal(blob.type,'image/png');
            const url = 'blob:preview-'+reads.length;
            live.add(url);
            return url;
        },
        revokeObjectURL(url) { assert.ok(live.delete(url)); }
    };
    p.ctx.Image = class {
        naturalWidth = 1;
        naturalHeight = 1;
        async decode() { assert.ok(live.has(this.src)); }
    };
    p.ctx.uploadData = async (blob, header) => { assert.ok(header); return blob.arrayBuffer(); };
    p.ctx.read = (path,request) => new Promise((resolve,reject) => reads.push({path,request,resolve,reject}));
    vm.runInContext('requestImagePreview = path => confirmFilePreview(path,read)',p.ctx);
    const [button] = p.render({path:'c:/work/chart.png'});
    return {...p, reads, live, button, open:() => button.onclick({isTrusted:true}),
        confirm:() => p.elements.fileRead.onclick({isTrusted:true}),
        png: () => new Blob([Buffer.from(png.split(',')[1],'base64')],{type:'image/png'})};
}

test('desktop path reads require exact-path confirmation, never run on arrival and keep the decoded preview offline', async () => {
    const p = desktopPanel(), e = p.elements;
    p.button.onclick({isTrusted:false});
    assert.ok(!e.filePreview.open);
    p.open();
    assert.equal(e.fileDevice.textContent,'Test desktop');
    assert.equal(e.filePath.textContent,'/C:/work/chart.png');
    await e.fileRead.onclick({isTrusted:false});
    e.fileCancel.onclick();
    assert.equal(p.reads.length,0);
    p.open();
    const transfer = p.confirm();
    await p.confirm();
    assert.equal(p.reads.length,1);
    assert.equal(p.reads[0].path,e.filePath.textContent);
    p.reads[0].resolve(p.png());
    await transfer;
    assert.equal(e.filePreview.open,false);
    assert.equal(e.filePath.textContent,'');
    assert.equal(e.preview.open,true);
    assert.deepEqual([...p.live],[e.original.src]);
    p.ctx.disconnectImages();
    p.ctx.resumeImages();
    assert.equal(e.preview.open,true);
    assert.equal(p.reads.length,1);
    assert.equal(p.live.size,1);
    p.ctx.resetImages();
    assert.equal(p.live.size,0);
    assert.equal(e.preview.open,false);
    assert.equal(e.original.src,undefined);
    assert.deepEqual(p.requests,[]);
});

test('a timed out desktop image can be retried explicitly in the same confirmation', async () => {
    const p = desktopPanel();
    p.open();
    const first = p.confirm();
    p.reads[0].request.abort();
    p.reads[0].reject(Error());
    await first;
    assert.match(p.elements.fileStatus.textContent,/超时/);
    assert.equal(p.elements.fileRead.disabled,false);
    assert.equal(p.reads.length,1);
    const next = p.confirm();
    assert.ok(!p.reads[1].request.signal.aborted);
    p.reads[1].resolve(p.png());
    await next;
    assert.ok(p.elements.preview.open);
    p.ctx.closeImage();
    assert.equal(p.live.size,0);
});

test('desktop binary previews release their URL when decoding fails or a dialog is dismissed mid-decode', async () => {
    for (const cancel of [false,true]) {
        const p = desktopPanel();
        let finish;
        p.ctx.Image = class {
            decode() { return new Promise((resolve,reject) => { finish = cancel ? resolve : reject; }); }
        };
        p.open();
        const pending = p.confirm();
        p.reads[0].resolve(p.png());
        await tick();
        assert.equal(p.live.size,1);
        if (cancel) {
            p.ctx.disconnectImages();
            assert.equal(p.live.size,0);
        }
        finish();
        await pending;
        assert.ok(!p.elements.preview.open);
        assert.equal(p.live.size,0);
    }
});

test('closing, changing thread and disconnecting cancel pending reads and ignore late desktop pixels', async () => {
    for (const stop of ['resetImages','disconnectImages','closeImage']) {
        const p = desktopPanel();
        p.open();
        const stale = p.elements.fileRead.onclick;
        const transfer = p.confirm();
        p.ctx[stop]();
        assert.equal(p.reads[0].request.signal.aborted,true);
        p.ctx.resumeImages();
        p.open();
        await stale({isTrusted:true});
        p.reads[0].resolve(p.png());
        await transfer;
        assert.equal(p.reads.length,1);
        assert.equal(p.elements.filePreview.open,true);
        assert.deepEqual(p.writes,[]);
    }
});

test('unavailable, oversized or unsupported files allow a manual retry without feeding a URL to the decoder', async () => {
    const p = desktopPanel();
    p.open();
    const oversized = Buffer.from(png.split(',')[1],'base64');
    oversized.writeUInt32BE(0x7fffffff,16);
    const cases = [null,{size:8*1024*1024+1,type:'image/png'},new Blob([oversized],{type:'image/png'}),
        new Blob(['<svg/>'],{type:'image/svg+xml'})];
    for (const item of cases) {
        const transfer = p.confirm();
        if (item) p.reads.at(-1).resolve(item);
        else p.reads.at(-1).reject(new Error('gone'));
        await transfer;
        assert.ok(p.elements.fileStatus.textContent);
        assert.equal(p.elements.fileRead.disabled,false);
        assert.deepEqual(p.writes,[]);
    }
    assert.equal(p.reads.length,cases.length);
});

test('path-only history preserves a deferred read before visibility, in flight and across reconnect', async () => {
    for (const stage of ['lazy','reading','offline','retry','microtask']) {
        const p = panel(stage !== 'microtask');
        const imageRef = {turnId:'turn',itemId:'i',index:0,sourceKey:'original'};
        const item = {type:'imageGeneration',id:'i',savedPath:'/work/plot.png'};
        const source = entry => p.ctx.itemContent(entry,'a','turn').images[0];
        const [card] = p.render(source({...item,imageRef}));
        if (stage === 'reading' || stage === 'offline' || stage === 'retry') p.show(card);
        if (stage === 'offline') p.ctx.disconnectImages();
        if (stage === 'retry') {
            p.requests[0].reject(Error('temporary failure'));
            await tick();
            card.onclick();
        }
        assert.equal(p.render(source(item))[0],card,stage);
        if (stage === 'lazy') assert.equal(p.requests.length,0);
        if (stage === 'offline') p.ctx.resumeImages();
        if (stage !== 'microtask') p.show(card);
        await tick();
        assert.equal(p.requests.length,stage === 'offline' || stage === 'retry' ? 2 : 1);
        if (stage === 'offline') {
            p.requests[0].resolve({url:png});
            await tick();
            assert.deepEqual(p.writes,[]);
        }
        const request = p.requests.at(-1);
        assert.deepEqual({...request.params},{threadId:'a',...imageRef});
        request.resolve({url:png});
        await tick();
        assert.deepEqual(p.writes,[png]);
        card.firstElementChild.onload();
        assert.equal(card.disabled,false);
    }
});

test('waiting references keep their queue position and use a later path only for confirmed fallback', async () => {
    const p = panel(), paths = [];
    p.ctx.read = value => paths.push(value);
    vm.runInContext('requestImagePreview = read',p.ctx);
    const source = fields => p.ctx.itemContent({type:'imageGeneration',id:'i',...fields},'a','turn').images[0];
    const imageRef = {turnId:'turn',itemId:'i',index:0};
    const others = [ref('first'),ref('second')];
    const cards = p.render(...others,source({imageRef}),ref('fourth'));
    p.show(...cards);
    const pathOnly = source({savedPath:'/work/plot.png'});
    assert.equal(p.render(...others,pathOnly,ref('fourth'))[2],cards[2]);
    p.requests[0].resolve({url:png});
    await tick();
    assert.deepEqual({...p.requests[2].params},{threadId:'a',...imageRef});
    p.requests[2].reject({code:-32601});
    await tick();
    assert.deepEqual(paths,[]);
    cards[2].onclick({isTrusted:true});
    assert.deepEqual(paths,['/work/plot.png']);
});

test('a path arriving after a failed read replaces the error without retrying the reference', async () => {
    const p = panel(), paths = [];
    p.ctx.read = value => paths.push(value);
    vm.runInContext('requestImagePreview = read',p.ctx);
    const source = fields => p.ctx.itemContent({type:'imageView',id:'i',...fields},'a','turn').images[0];
    const [card] = p.render(source({imageRef:{turnId:'turn',itemId:'i',index:0}}));
    p.show(card);
    p.requests[0].reject({code:-32601});
    await tick();
    const [fallback] = p.render(source({path:'/work/later.png'}));
    assert.equal(fallback.className,'pathPreview');
    assert.deepEqual(paths,[]);
    fallback.onclick({isTrusted:true});
    assert.deepEqual(paths,['/work/later.png']);
    assert.equal(p.requests.length,1);
});

test('a superseded deferred read cannot write pixels after a path-only refresh', async () => {
    const imageRef = {turnId:'turn',itemId:'i',index:0,sourceKey:'first'};
    const item = {type:'imageGeneration',id:'i',savedPath:'/work/plot.png',fileId:'f'};
    for (const change of [
        {savedPath:'/other/plot.png'}, {fileId:'new'}, {imageRef:{...imageRef,sourceKey:'second'}},
        {imageRef:{...imageRef,index:2}}, {result:'data:image/png;base64,AAAA'}
    ]) {
        const p = panel();
        const source = fields => p.ctx.itemContent({...item,...fields},'a','turn').images[0];
        const [card] = p.render(source({imageRef}));
        p.show(card);
        assert.equal(p.render(source({}))[0],card);
        assert.notEqual(p.render(source(change))[0],card);
        p.requests[0].resolve({url:png});
        await tick();
        assert.deepEqual(p.writes,[]);
    }
});

test('file IDs, turns, item types, content slots and malformed references cannot alias a decoded image', () => {
    const p = panel(false);
    const live = {id:'gen',type:'imageGeneration',fileId:'old',savedPath:'/a.png',result:png};
    const past = {...live,result:''};
    for (const [item,turn] of [
        [{...past,fileId:'next'}], [past,'another'], [{...past,id:'other'}],
        [{id:'gen',type:'imageView',path:'/a.png'}],
        [{...past,imageRef:{turnId:'turn',itemId:'gen',index:0,sourceKey:'x'.repeat(1025)}}]
    ]) {
        const [card] = p.render(...p.ctx.itemContent(live,'a','turn').images);
        const [next] = p.render(...p.ctx.itemContent(item,'a',turn || 'turn').images);
        assert.notEqual(next,card);
        assert.equal(next.tagName,'small');
    }
    const slot = (...content) => p.ctx.itemContent({id:'u',type:'userMessage',content},'a','turn').images;
    const [card] = p.render(...slot({type:'image',url:png}));
    assert.notEqual(p.render(...slot({type:'text',text:'shift'},{type:'localImage',path:'/a.png'}))[0],card);
});

test('path-only previews require a trusted click on a connected Android card and never use RPC or img.src', () => {
    const p = panel(), paths = [];
    p.ctx.read = value => paths.push(value);
    vm.runInContext('requestImagePreview = read',p.ctx);
    const slot = url => p.ctx.itemContent({id:'u',type:'userMessage',content:[{type:'image',url}]},'a','turn').images;
    const [card] = p.render(...slot('file:///C:/work/shot%201.png'));
    assert.equal(card.tagName,'button');
    p.elements.transcript.querySelectorAll = selector => selector === 'button.pathPreview' ? [card] : [];
    card.onclick({isTrusted:false});
    p.ctx.disconnectImages();
    assert.equal(card.disabled,true);
    card.onclick({isTrusted:true});
    assert.deepEqual(paths,[]);
    p.ctx.resumeImages();
    assert.equal(card.disabled,false);
    card.onclick({isTrusted:true});
    assert.equal(p.render(...slot('file://remote/work/shot.png'))[0].tagName,'small');
    card.onclick({isTrusted:true});
    assert.deepEqual(paths,['/C:/work/shot 1.png']);
    assert.deepEqual(p.requests,[]);
    assert.deepEqual(p.writes,[]);
});

test('project-relative attachments resolve against their own conversation directory', () => {
    const p = panel();
    const item = {type:'imageGeneration',id:'i',savedPath:'./figs/chart.png'};
    const source = cwd => p.ctx.itemContent(item,'a','turn',cwd).images[0];
    assert.equal(source('/home/me/project').path,'/home/me/project/figs/chart.png');
    assert.equal(source('C:\\project\\').path,'C:/project/figs/chart.png');
    assert.equal(source('/').path,'/figs/chart.png');
    const [card] = p.render(source('/project'));
    assert.notEqual(p.render(source('/changed'))[0],card);
    assert.deepEqual(p.requests,[]);
    assert.deepEqual(p.writes,[]);
});

test('a newer reference replaces an undecodable live image even across reconnect', async () => {
    const p = panel(), part = entry => p.ctx.itemContent({id:'u',type:'userMessage',
        content:[{type:'image',...entry}]},'a','turn').images[0];
    const [card] = p.render(part({url:'iVBORw0KGgoAAA'}));
    p.show(card);
    const imageRef = {turnId:'turn',itemId:'u',index:0,sourceKey:'recovered'};
    assert.equal(p.render(part({imageRef}))[0],card);
    card.firstElementChild.onerror();
    card.onclick();
    assert.deepEqual({...p.requests[0].params},{threadId:'a',...imageRef});
    p.ctx.disconnectImages();
    p.ctx.resumeImages();
    p.show(card);
    assert.equal(p.requests.length,2);
    p.requests[1].resolve({url:png});
    await tick();
    card.firstElementChild.onload();
    assert.equal(card.firstElementChild.src,png);
    assert.equal(card.disabled,false);
});

test('a path can recover after offline decoding fails and a bad replacement cannot keep showing old pixels', () => {
    const p = panel(), paths = [];
    p.ctx.read = value => paths.push(value);
    vm.runInContext('requestImagePreview = read',p.ctx);
    const gen = result => p.ctx.itemContent({type:'imageGeneration',id:'i',result,savedPath:'/plot.png'},'a','turn').images[0];
    const [first] = p.render(gen(png));
    p.show(first);
    first.firstElementChild.onload();
    first.onclick();
    const [next] = p.render(gen('data:image/png;base64,AAAA'));
    assert.notEqual(next,first);
    assert.equal(p.elements.preview.open,false);
    const [broken] = p.render(gen('iVBORw0KGgoAAA'));
    p.show(broken);
    p.elements.transcript.querySelectorAll = () => [broken];
    p.ctx.disconnectImages();
    broken.firstElementChild.onerror();
    assert.equal(broken.disabled,true);
    p.ctx.resumeImages();
    broken.onclick({isTrusted:true});
    assert.deepEqual(paths,['/plot.png']);
});

test('an expired Codex reference offers a separate manual preview without sending paths in RPC', async () => {
    const p = panel(), paths = [];
    p.ctx.read = value => paths.push(value);
    vm.runInContext('requestImagePreview = read',p.ctx);
    const imageRef = {turnId:'turn',itemId:'i',index:0};
    const item = {id:'i',type:'imageGeneration',imageRef,savedPath:'/work/result.png'};
    const [card] = p.render(...p.ctx.itemContent(item,'a','turn').images);
    p.show(card);
    assert.deepEqual({...p.requests[0].params},{threadId:'a',...imageRef});
    p.requests[0].reject({code:-32601});
    await tick();
    assert.deepEqual(paths,[]);
    assert.match(card.textContent,/查看远端图片/);
    card.onclick({isTrusted:true});
    assert.deepEqual(paths,['/work/result.png']);
    assert.equal(p.requests.length,1);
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

test('mouse zoom follows the pointer, left drag pans, double click fits or restores original size', () => {
    const p = panel(false), img = p.elements.original, canvas = p.canvas;
    Object.assign(img,{naturalWidth:1600,naturalHeight:1200,style:{}});
    Object.defineProperty(img,'clientWidth',{get:() => parseFloat(img.style.width) || img.naturalWidth});
    img.classList.add = () => {img.actual = true;};
    img.classList.contains = () => img.actual;
    Object.assign(canvas,{clientWidth:400,clientHeight:300,setPointerCapture(){},getBoundingClientRect:()=>({left:0,top:0})});
    p.ctx.enableImageGestures(img);
    p.ctx.imageScale(false);
    const e = {pointerId:1,pointerType:'mouse',target:img,button:0,clientX:100,clientY:100,preventDefault(){}};
    canvas.onwheel({...e,deltaY:-150});
    assert.ok(img.clientWidth > 400);
    assert.ok(Math.abs((canvas.scrollLeft+100)/img.clientWidth - .25) < .001);
    const before = canvas.scrollLeft;
    canvas.onpointerdown(e);
    canvas.onpointermove({...e,clientX:80});
    canvas.onpointerup(e);
    canvas.onpointermove({...e,clientX:50});
    assert.equal(canvas.scrollLeft,before+20);
    canvas.ondblclick(e);
    assert.equal(img.actual,false);
    assert.equal(canvas.scrollLeft,0);
    canvas.ondblclick(e);
    assert.equal(img.clientWidth,1600);
    assert.equal(canvas.scrollLeft,300);
});

test('touch zoom retains the focal pixel, handles finger changes and resets between images', () => {
    const p = panel(false), img = p.elements.original, canvas = p.canvas;
    img.naturalWidth = 1600;
    img.naturalHeight = 1200;
    img.style = {};
    Object.defineProperty(img, 'clientWidth', {get:() => parseFloat(img.style.width) || img.naturalWidth});
    img.classList.add = () => {img.actual = true;};
    img.classList.contains = () => img.actual;
    canvas.getBoundingClientRect = () => ({left:10,top:40});
    canvas.setPointerCapture = () => {};
    canvas.clientWidth = 400;
    canvas.clientHeight = 300;
    p.ctx.enableImageGestures(img);
    p.ctx.imageScale(false);
    const event = (pointerId,x,y,timeStamp) => ({pointerId,clientX:x+10,clientY:y+40,timeStamp,pointerType:'touch'});
    canvas.onpointerdown(event(1,100,150,0));
    canvas.onpointerdown(event(2,300,150,0));
    canvas.onpointermove(event(2,400,150,10));
    assert.equal(img.style.width,'600px');
    assert.equal(canvas.scrollLeft,50);
    assert.equal(canvas.scrollTop,75);
    canvas.onpointerup(event(2,400,150,20));
    canvas.onpointermove(event(1,80,100,30));
    assert.equal(canvas.scrollLeft,70);
    assert.equal(canvas.scrollTop,125);
    canvas.onpointercancel(event(1,80,100,31));
    for (const t of [120,260]) {
        canvas.onpointerdown(event(3,200,150,t));
        canvas.onpointerup(event(3,200,150,t+20));
    }
    assert.equal(img.actual,false);
    assert.equal(img.style.width,'');
    canvas.onpointerdown(event(4,80,150,300));
    img.resetGestures();
    canvas.onpointermove(event(4,30,150,320));
    assert.equal(canvas.scrollLeft,0);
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
