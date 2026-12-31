const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const code = fs.readFileSync(path.join(__dirname, '../src/RemoteDesk.Codex/wire.js'), 'utf8');
const Wire = vm.runInNewContext(code + '\nCodexWire', {TextDecoder, atob, btoa});
const hello = Buffer.from('HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: test-key\r\n\r\n');
function viewer() {
    const log = [];
    const wire = new Wire('test-key', stdio => log.push(stdio), msg => log.push(msg.text),
        pong => log.push(pong), () => log.push('closed'));
    return {log, write: buffer => wire.push(buffer.toString('base64'))};
}

test('fragmented UTF-8 across SSH reads with an interleaved ping', () => {
    const v = viewer(), body = Buffer.from(JSON.stringify({text:'持续生成'}));
    const split = body.indexOf(Buffer.from('持')) + 1;
    const stream = Buffer.concat([hello,Buffer.from([0x01, split]),body.subarray(0,split),
        Buffer.from([0x89,1,42,0x80,body.length-split]),body.subarray(split),Buffer.from([0x88,0])]);
    for (const byte of stream) v.write(Buffer.from([byte]));
    assert.deepEqual(v.log, [false,'Kg==','持续生成','closed']);
});

test('a malformed upgrade or an oversized frame never reaches the client', () => {
    assert.throws(() => viewer().write(Buffer.from(hello.toString().replace('test-key','invalid'))));
    const v = viewer();
    v.write(hello);
    assert.throws(() => v.write(Buffer.from([0x81,127,0,0,0,0,0,128,0,1])));
    assert.deepEqual(v.log,[false]);
});

test('private stdio is selected explicitly and preserves split Chinese messages', () => {
    const v = viewer();
    const source = Buffer.from('RD-CODEX-STDIO/1\r\n{"text":"原窗口"}\n{"text":"继续"}\n');
    for (let i=0; i<source.length; i+=3) v.write(source.subarray(i,i+3));
    assert.deepEqual(v.log,[true,'原窗口','继续']);
});

function loadPanel(narrow = false) {
    const elements = new Map(), sent = [];
    const element = id => {
        if (!elements.has(id)) elements.set(id,{value:'',children:[],contains(){return false;},setAttribute(){},
            add(){},replaceChildren(){if (id === 'effort') this.value = '';}});
        return elements.get(id);
    };
    const media = {matches:narrow, addEventListener(event, listener){this.change = listener;}};
    const ctx = vm.createContext({document:{getElementById:element,addEventListener(){}},matchMedia:()=>media,
        window:{RemoteCodex:{ready(){},close(){},send(raw){sent.push(JSON.parse(raw));return true;}}},
        cancelAnimationFrame(){},clearTimeout,setTimeout,atob,queueMicrotask,Option:class {}});
    for (const file of ['images.js','markdown-it.min.js','markdown.js','quota.js','questions.js'])
        vm.runInContext(fs.readFileSync(path.join(__dirname,'../src/RemoteDesk.Codex',file),'utf8'),ctx);
    const app = fs.readFileSync(path.join(__dirname,'../src/RemoteDesk.Codex/app.js'),'utf8');
    vm.runInContext(app,ctx);
    return {ctx, sent, element, media};
}

// Use the actual stdio framing, RPC queue and reconnect callbacks. Only the
// native send/receive boundary is synthetic; no account is queried or charged.
const limitsMethod = 'account/rateLimits/read';
const consumeMethod = 'account/rateLimitResetCredit/consume';
const quotaNow = 1800000000;
function limitsReply(overrides = {}) {
    return {accountId:'fixture-A', rateLimits:{planType:'plus',
        primary:{usedPercent:80, windowDurationMins:300, resetsAt:quotaNow + 3600},
        secondary:{usedPercent:30, windowDurationMins:10080, resetsAt:quotaNow + 86400}},
        rateLimitResetCredits:{availableCount:1, credits:[{id:'owned-card', status:'available',
            resetType:'codexRateLimits', title:'Fixture card', expiresAt:quotaNow+600}]}, ...overrides};
}
function quotaPanel(t) {
    const {ctx,element,sent} = loadPanel(true);
    const tick = () => new Promise(resolve => setImmediate(resolve));
    const timers = new Map();
    let now = quotaNow * 1000, next = 0, seq = 0, session = 0;
    ctx.Date = class extends Date {static now() {return now;}};
    ctx.setTimeout = (callback, ms) => { timers.set(++next,{callback,time:now+ms}); return next; };
    ctx.clearTimeout = id => timers.delete(id);
    ctx.crypto = require('node:crypto').webcrypto;
    ctx.CodexWire = Wire;
    ctx.window.RemoteCodex.ack = () => {};
    t.after(() => { ctx.window.codexClosed(); timers.clear(); });
    async function advance(ms) {
        now += ms;
        for (const [id,{callback,time}] of [...timers]) {
            if (time <= now && timers.delete(id)) callback();
        }
        await tick();
    }
    ctx.document.createElement = ctx.document.createDocumentFragment = tag => ({
        tag, children:[], setAttribute(){}, append(...nodes){this.children.push(...nodes);}
    });
    for (const id of ['quotaWindows','quotaCards']) Object.assign(element(id), {
        append(...nodes){this.children.push(...nodes);}, replaceChildren(){this.children=[];}
    });
    for (const id of ['quotaRefresh','quotaCancel']) element(id).focus = () => {ctx.document.activeElement = element(id);};
    const dialog = Object.assign(element('quotaPanel'), {
        open:false, showModal(){this.open=true;}, close(){this.open=false;}
    });
    const open = () => element('quotaToggle').onclick();
    const card = () => element('quotaCards').children.find(row => row.className === 'quotaCard')?.children[1];
    const back = () => ctx.window.codexBack();
    const submit = () => element('quotaSubmit').onclick();
    const requests = method => sent.filter(item => item.method === method);
    const writes = () => requests(consumeMethod);
    const reads = () => requests(limitsMethod);
    async function output(data) {
        ctx.window.codexOutput(Buffer.from(data).toString('base64'), seq++, 'session-'+session);
        await tick();
    }
    const message = data => output(JSON.stringify(data)+'\n');
    const reply = (request,result) => message({id:request.id,result});
    const read = data => reply(reads().at(-1),data);
    async function connect() {
        ctx.window.codexConnected('Owned host','session-'+(++session)); seq = 0;
        await output('RD-CODEX-STDIO/2\r\n');
        await reply(requests('initialize').at(-1),{});
        for (const method of ['thread/list','model/list']) await reply(requests(method).at(-1),{data:[]});
        assert.deepEqual(reads().at(-1).params,{});
    }
    async function show(data=limitsReply()) { await connect(); await read(data); open(); }
    return {ctx,element,dialog,open,card,back,submit,tick,advance,message,reply,read,reads,writes,requests,connect,show};
}

test('quota failure never blocks the draft or history on an older remote', async t => {
    const p = quotaPanel(t);
    await p.connect();
    p.open();
    p.element('prompt').value = 'keep this draft';
    p.element('prompt').oninput();
    await p.message({id:p.reads()[0].id,error:{code:-32601,message:'Unsupported method'}});
    assert.match(p.element('quotaState').textContent,/不支持/);
    assert.equal(p.element('quotaBadge').textContent,'');
    assert.equal(p.element('send').disabled,false);
    p.back();
    p.element('refresh').onclick();
    await p.tick();
    const history = p.requests('thread/list');
    assert.equal(history.length,2);
    await p.reply(history[1],{data:[]});
    assert.equal(p.element('listStatus').textContent,'');
    assert.equal(p.element('prompt').value,'keep this draft');
    assert.equal(p.writes().length,0);
});

test('Back cancels a card review before closing the quota dialog without spending', async t => {
    const p = quotaPanel(t);
    await p.show();
    assert.equal(p.element('quotaBadge').textContent,'20%');
    const [primary,weekly] = p.element('quotaWindows').children;
    assert.equal(primary.children[1].value,20);
    assert.equal(weekly.children[1].value,70);
    assert.match(primary.children[2].textContent,/重置.*1 小时/);
    p.card().onclick();
    assert.equal(p.element('quotaConfirm').hidden,false);
    assert.match(p.element('quotaReview').textContent,/Owned host.*Fixture card/);
    assert.equal(p.ctx.document.activeElement,p.element('quotaCancel'));
    await p.advance(61000);
    assert.equal(p.element('quotaConfirm').hidden,false);
    assert.equal(p.reads().length,1);
    assert.equal(p.back(),true);
    assert.equal(p.dialog.open,true);
    assert.equal(p.element('quotaConfirm').hidden,true);
    assert.equal(p.back(),true);
    assert.equal(p.dialog.open,false);
    await p.submit();
    assert.equal(p.reads().length,1);
    assert.deepEqual(p.writes(),[]);
});

test('confirm rechecks eligibility, blocks repeat clicks, and reads back the new balance', async t => {
    const p = quotaPanel(t);
    const named = limitsReply({accountId:null});
    await p.show(named);
    const stale = p.card();
    stale.onclick();
    assert.equal(p.writes().length,0);
    const done = p.submit();
    await p.submit();
    assert.equal(p.reads().length,2);
    assert.equal(p.writes().length,0);
    await p.read(named);
    stale.onclick();
    await p.submit();
    assert.equal(p.writes().length,1);
    const req = p.writes()[0];
    assert.equal(req.params.creditId,'owned-card');
    assert.match(req.params.idempotencyKey,/^[a-f0-9-]{36}$/);
    await p.reply(req,{outcome:'reset'});
    assert.equal(p.reads().length,3);
    await p.read(limitsReply({accountId:null,rateLimits:{primary:{usedPercent:0}},
        rateLimitResetCredits:{availableCount:0,credits:[]}}));
    await done;
    assert.match(p.element('quotaResult').textContent,/已重置/);
    assert.equal(p.element('quotaBadge').textContent,'100%');
    assert.equal(p.card(),undefined);
    assert.equal(p.writes().length,1);
});

test('reconnect only reads state; explicit retry of an uncertain redemption reuses its key', async t => {
    const p = quotaPanel(t);
    await p.show();
    p.card().onclick();
    const first = p.submit();
    await p.tick();
    await p.read(limitsReply());
    const original = p.writes()[0];
    assert.ok(original);
    p.ctx.window.codexReconnecting(1,4);
    await first;
    assert.equal(p.element('quotaSubmit').disabled,true);
    await p.connect();
    await p.read(limitsReply());
    await p.reply(original,{outcome:'reset'}); // Old socket's reply cannot finish a new attempt.
    assert.equal(p.writes().length,1);
    assert.match(p.element('quotaResult').textContent,/未确认/);
    p.card().onclick();
    const retry = p.submit();
    await p.tick();
    await p.read(limitsReply());
    const again = p.writes()[1];
    assert.deepEqual(again.params,original.params);
    assert.notEqual(again.id,original.id);
    await p.reply(again,{outcome:'alreadyRedeemed'});
    await p.read(limitsReply({rateLimitResetCredits:{availableCount:0}}));
    await retry;
    assert.match(p.element('quotaResult').textContent,/已使用/);
    assert.equal(p.writes().length,2);
});

test('changed account, expired card, or reopening during preflight aborts the pending write', async t => {
    for (const reason of ['account','expired','reopened']) {
        const p = quotaPanel(t);
        await p.show();
        p.card().onclick();
        const done = p.submit();
        await p.tick();
        if (reason === 'expired') await p.advance(600000);
        if (reason === 'reopened') { p.back(); p.open(); }
        const current = limitsReply(reason === 'account' ? {accountId:'fixture-B'} : {});
        await p.read(current);
        assert.deepEqual(p.writes(),[], reason);
        await p.read(current);
        await done;
        assert.match(p.element('quotaResult').textContent,/未提交/);
    }
});

test('automatic selection requires a known account and fresh count-only data', async t => {
    const p = quotaPanel(t);
    const count = {availableCount:1,credits:null};
    await p.show(limitsReply({accountId:null,rateLimitResetCredits:count}));
    assert.equal(p.card(),undefined);
    const automatic = limitsReply({rateLimitResetCredits:count});
    await p.message({method:'account/updated'});
    await p.read(automatic);
    p.card().onclick();
    const done = p.submit();
    await p.tick();
    await p.read(automatic);
    const req = p.writes()[0];
    assert.deepEqual(Object.keys(req.params),['idempotencyKey']);
    await p.reply(req,{outcome:'nothingToReset'});
    await p.read(automatic);
    await done;
    assert.match(p.element('quotaResult').textContent,/没有需要重置/);
});

test('sparse limit events coalesce, then a full read refreshes the badge and keeps cards', async t => {
    const p = quotaPanel(t);
    await p.show();
    for (let n=0;n<3;n++) await p.message({method:'account/rateLimits/updated',params:{rateLimits:{}}});
    await p.advance(14999);
    assert.equal(p.reads().length,1);
    await p.advance(1);
    assert.equal(p.reads().length,2);
    await p.read(limitsReply({rateLimits:{primary:{usedPercent:68}}}));
    assert.equal(p.element('quotaBadge').textContent,'32%');
    assert.equal(p.card().disabled,false);
    assert.deepEqual(p.writes(),[]);
});

test('closing details, cancelling a selection or completing an older read cannot swallow new usage', async t => {
    for (const phase of ['closing','selecting','reading']) {
        const p = quotaPanel(t);
        await p.show();
        if (phase === 'selecting') p.card().onclick();
        if (phase === 'reading') { p.element('quotaRefresh').onclick(); await p.tick(); }
        await p.message({method:'account/rateLimits/updated'});
        if (phase === 'reading') await p.read(limitsReply());
        if (phase === 'selecting') { await p.advance(15001); p.back(); }
        p.back();
        const previous = p.reads().length;
        await p.advance(15000);
        assert.equal(p.reads().length,previous+1,phase);
        await p.read(limitsReply({rateLimits:{primary:{usedPercent:46}}}));
        assert.equal(p.element('quotaBadge').textContent,'54%');
        assert.equal(p.writes().length,0);
    }
});

test('a late reset is rechecked with bounded backoff even with details closed', async t => {
    const p = quotaPanel(t);
    const late = limitsReply({rateLimits:{primary:{usedPercent:100,resetsAt:quotaNow+1}}});
    await p.show(late);
    p.back();
    for (const delay of [2500,5000,20000,60000]) {
        const count = p.reads().length;
        await p.advance(delay);
        assert.equal(p.reads().length,count+1);
        await p.read(late);
    }
    await p.advance(1800000);
    assert.equal(p.reads().length,5);
});

test('a card expiring during review cannot be confirmed or charged',async t => {
    const p = quotaPanel(t);
    await p.show();
    p.card().onclick();
    await p.advance(600000);
    assert.equal(p.element('quotaConfirm').hidden,true);
    assert.match(p.element('quotaResult').textContent,/到期.*未提交/);
    await p.read(limitsReply({rateLimitResetCredits:{availableCount:0}}));
    await p.submit();
    assert.equal(p.card(),undefined);
    assert.equal(p.writes().length,0);
});

test('a natural recovery during confirmation aborts the write and shows fresh quota', async t => {
    const p = quotaPanel(t);
    await p.show();
    p.card().onclick();
    const done = p.submit();
    await p.tick();
    const restored = limitsReply({rateLimits:{primary:{usedPercent:0}}});
    await p.read(restored);
    await p.read(restored);
    await done;
    assert.equal(p.writes().length,0);
    assert.match(p.element('quotaResult').textContent,/已恢复/);
    assert.equal(p.element('quotaBadge').textContent,'100%');
});

test('a stale list or count after success cannot offer the consumed credit again', async t => {
    for (const data of [limitsReply(),limitsReply({rateLimitResetCredits:{availableCount:1,credits:null}})]) {
        const p = quotaPanel(t);
        await p.show(data);
        p.card().onclick();
        p.element('quotaBody').scrollTop = 900;
        const done = p.submit();
        await p.tick();
        await p.read(data);
        await p.reply(p.writes()[0],{outcome:'reset'});
        await p.read(data);
        await done;
        assert.equal(p.element('quotaBody').scrollTop,0);
        assert.equal(p.card(),undefined);
        assert.match(p.element('quotaCount').textContent,/同步/);
        await p.advance(5000);
        assert.equal(p.reads().length,4);
        await p.read(limitsReply({rateLimitResetCredits:{availableCount:0,credits:[]}}));
        assert.match(p.element('quotaCount').textContent,/^0/);
        assert.equal(p.writes().length,1);
    }
});

test('a changed count after a lost automatic redemption reply is not a reason to generate a new key', async t => {
    const p = quotaPanel(t);
    const count = availableCount => limitsReply({rateLimitResetCredits:{availableCount,credits:null}});
    await p.show(count(2));
    p.card().onclick();
    const done = p.submit();
    await p.tick();
    await p.read(count(2));
    await p.advance(60000);
    await p.read(count(1));
    await done;
    assert.match(p.card().textContent,/重试/);
    p.card().onclick();
    const retry = p.submit();
    await p.tick();
    await p.read(count(1));
    assert.deepEqual(p.writes()[1].params,p.writes()[0].params);
    await p.reply(p.writes()[1],{outcome:'alreadyRedeemed'});
    await p.read(count(1));
    await retry;
    assert.match(p.card().textContent,/使用重置卡/);
});

test('an old account cannot leave a success notice or an uncertain retry on the next one',async t => {
    for (const received of [true,false]) {
        const p = quotaPanel(t);
        await p.show();
        p.card().onclick();
        const done = p.submit();
        await p.tick();
        await p.read(limitsReply());
        if (received) await p.reply(p.writes()[0],{outcome:'reset'});
        else await p.message({method:'account/updated'});
        await p.read(limitsReply({accountId:'fixture-B'}));
        if (!received) await p.reply(p.writes()[0],{outcome:'reset'});
        await done;
        assert.equal(p.element('quotaResult').hidden,true);
        assert.match(p.card().textContent,/使用重置卡/);
        assert.equal(vm.runInContext('leaveWarning()',p.ctx),'');
    }
});

test('hard disconnect still warns about an unresolved write after details were closed', async t => {
    const p = quotaPanel(t);
    await p.show();
    p.card().onclick();
    const done = p.submit();
    await p.tick();
    await p.read(limitsReply());
    p.back();
    p.ctx.window.codexClosed('SSH dropped');
    await done;
    assert.match(p.element('status').textContent,/SSH dropped.*未确认/);
    assert.equal(p.writes().length,1);
});

test('an oversized quota reply only fails the quota request, leaving the conversation usable',async t => {
    const p = quotaPanel(t);
    p.ctx.CodexWire = vm.runInNewContext(code.replace('8 * 1024 * 1024','512') + '\nCodexWire',{TextDecoder,atob,btoa});
    await p.connect();
    p.open();
    await p.read({unexpected:'x'.repeat(800)});
    assert.match(p.element('quotaState').textContent,/过大/);
    assert.equal(vm.runInContext('connected && !closed',p.ctx),true);
    p.element('quotaRefresh').onclick();
    await p.tick();
    await p.read(limitsReply());
    assert.equal(p.element('quotaBadge').textContent,'20%');
});

test('account change invalidates old read responses and card actions even if SSH stays open', async t => {
    const p = quotaPanel(t);
    await p.show();
    const stale = p.card();
    stale.onclick();
    const done = p.submit();
    await p.tick();
    const old = p.reads().at(-1);
    await p.message({method:'account/updated'});
    await p.read(limitsReply({accountId:'fixture-B', rateLimits:{primary:{usedPercent:77}},
        rateLimitResetCredits:{availableCount:0,credits:[]}}));
    await p.reply(old,limitsReply());
    await done;
    stale.onclick();
    await p.submit();
    assert.equal(p.element('quotaBadge').textContent,'23%');
    assert.equal(p.element('quotaConfirm').hidden,true);
    assert.equal(p.card(),undefined);
    assert.deepEqual(p.writes(),[]);
});

test('a timed-out card redemption recovers by reading and never repeats the write on its timer', async t => {
    const p = quotaPanel(t);
    await p.show();
    p.card().onclick();
    const done = p.submit();
    await p.tick();
    await p.read(limitsReply());
    await p.advance(60000);
    assert.equal(p.reads().length,3);
    await p.read(limitsReply());
    await done;
    assert.match(p.element('quotaResult').textContent,/未确认/);
    await p.advance(60000);
    await p.read(limitsReply());
    assert.equal(p.reads().length,4);
    assert.equal(p.writes().length,1);
});

test('v2 marker distinguishes protected stdio even with a split handshake', () => {
    const calls = [];
    const wire = new Wire('', (...args) => calls.push(args), msg => calls.push(msg.text));
    for (const byte of Buffer.from('RD-CODEX-STDIO/2\r\n{"text":"ok"}\n'))
        wire.push(Buffer.from([byte]).toString('base64'));
    assert.deepEqual(calls, [[true,true], 'ok']);
});

test('a matched oversized image read can be skipped without losing the next event', () => {
    const small = vm.runInNewContext(code.replace('8 * 1024 * 1024','512') + '\nCodexWire',{TextDecoder,atob,btoa});
    for (const stdio of [true,false]) {
        const calls = [];
        const wire = new small('test-key',()=>{},msg=>calls.push(msg.text),null,null,id=>{calls.push(id);return true;});
        const body = Buffer.from(JSON.stringify({id:4,result:{url:'x'.repeat(940)}}));
        const next = Buffer.from('{"text":"ok"}');
        const data = stdio ? Buffer.concat([Buffer.from('RD-CODEX-STDIO/1\r\n'),body,Buffer.from('\n'),next,Buffer.from('\n')]) :
            Buffer.concat([hello,Buffer.from([129,126,body.length >> 8, body.length & 255]),body,Buffer.from([129,next.length]),next]);
        for (let i=0; i<data.length; i+=60) wire.push(data.subarray(i,i+60).toString('base64'));
        assert.deepEqual(calls,[4,'ok']);
    }
});

test('image references stay scoped to the actual thread, turn, item and full content index', () => {
    const {ctx} = loadPanel();
    const result = vm.runInContext('itemContent',ctx);
    const imageRef = {turnId:'t',itemId:'u',index:1,sourceKey:'key'};
    const message = {type:'userMessage',id:'u',content:[{type:'text',text:'look'},{type:'image',imageRef}]};
    const {text,images} = result(message,'thread','t');
    assert.equal(text,'look');
    assert.deepEqual({...images[0].params},{...imageRef,threadId:'thread'});
    for (const wrong of [{turnId:'other'},{itemId:'other'},{index:0}]) {
        message.content[1].imageRef = {...imageRef,...wrong};
        assert.equal(result(message,'thread','t').images[0].params, undefined);
    }
});

test('generation and tool images use raster data only, Markdown remains intact for parsing', () => {
    const {ctx} = loadPanel();
    const decode = vm.runInContext('rasterUrl',ctx);
    const result = vm.runInContext('itemContent',ctx);
    const raw = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=';
    const url = 'data:image/png;base64,' + raw;
    for (const item of [
        {type:'imageGeneration',result:raw},
        {type:'mcpToolCall',result:{content:[{type:'image',data:raw}]}},
        {type:'dynamicToolCall',contentItems:[{type:'inputImage',imageUrl:url}]},
        {type:'functionCallOutput',output:[{type:'input_image',image_url:url}]}
    ]) {
        const shown = result(item,'thread','turn');
        assert.equal(shown.images[0].url,url);
        assert.equal(shown.text,'');
    }
    for (const value of ['UklGR','https://example.com/1.png','data:image/svg+xml;base64,PHN2Zy8+','file:///example.png','javascript:bad()'])
        assert.equal(decode(value),'');
    assert.equal(result({type:'imageView',path:'C:\\QA\\shot.png'}).images[0].file,'shot.png');
    const text = '![preview]('+url+')';
    assert.equal(result({type:'agentMessage',text}).text,text);
});

test('legacy image parameter rejection retries read only and remembers the fallback', async () => {
    const {ctx} = loadPanel();
    const calls = await vm.runInContext('(async()=>{const calls=[];rpc=async(m,p)=>{calls.push([m,p.itemsView,p.deferImages]);if(p.deferImages) throw Object.assign(Error("deferImages"),{code:-32602});return {data:[]}}; await turnPage("a",null);await turnPage("a","next");return calls})()',ctx);
    assert.deepEqual(Array.from(calls,c=>Array.from(c)),[
        ['thread/turns/list','full',true],['thread/turns/list','full',undefined],['thread/turns/list','full',undefined]]);
});

test('legacy history omits only the rejected itemsView field and keeps paging and status checks', async () => {
    const {ctx} = loadPanel(true);
    const {calls,first} = await vm.runInContext(`(async()=>{
        const calls=[];
        rpc=async(method,p)=>{
            calls.push([method,p.cursor,p.limit,p.itemsView,p.deferImages]);
            if ('itemsView' in p) throw Object.assign(Error('unknown field "itemsView"'),{code:-32602});
            return {data:[{id:'t'}],nextCursor:'older'};
        };
        const first=await turnPage('a','start');
        await turnPage('a',first.nextCursor);
        await turnPage('a',null,{statusOnly:true});
        return {calls,first};
    })()`,ctx);
    assert.deepEqual(Array.from(calls,c=>Array.from(c)),[
        ['thread/turns/list','start',6,'full',true],['thread/turns/list','start',6,undefined,true],
        ['thread/turns/list','older',6,undefined,true],['thread/turns/list',null,1,undefined,true]]);
    assert.ok(!first.data[0].imagesOmitted);
});

test('a legacy server without either optional history field stops after one oversized turn', async () => {
    const {ctx} = loadPanel(true);
    const calls = await vm.runInContext(`(async()=>{
        const calls=[];
        rpc=async(method,p)=>{
            calls.push([p.cursor,p.limit,p.itemsView,p.deferImages]);
            if ('deferImages' in p) throw Object.assign(Error('unknown field deferImages'),{code:-32602});
            if ('itemsView' in p) throw Object.assign(Error('unknown field itemsView'),{code:-32602});
            throw Object.assign(Error('large'),{code:-32090});
        };
        try { await turnPage('a','same'); }
        catch(e) { if(e.code === -32090) return calls; throw e; }
        throw Error('oversized turn should fail');
    })()`,ctx);
    assert.deepEqual(Array.from(calls,c=>Array.from(c)),[
        ['same',6,'full',true],['same',6,'full',undefined],
        ['same',6,undefined,undefined],['same',1,undefined,undefined]]);
});

test('history keeps generated, tool and follow-up images omitted by Codex summaries', async () => {
    const {run} = multitaskPanel();
    await run(`
        const original = rpc, visible = [];
        const bytes = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=";
        rpc = async (method,p) => {
            if(method !== 'thread/turns/list') return original(method,p);
            const items = [
                {type:'userMessage',id:'u1',content:[{type:'text',text:'first'}]},
                {type:'imageGeneration',id:'g',result:bytes},
                {type:'mcpToolCall',id:'m',result:{content:[{type:'image',data:bytes}]}},
                {type:'functionCallOutput',id:'o',output:[{type:'input_image',image_url:'data:image/png;base64,'+bytes}]},
                {type:'userMessage',id:'u2',content:[{type:'image',url:'data:image/png;base64,'+bytes}]},
                {type:'agentMessage',id:'a',text:'done'}
            ];
            return {data:[{id:'t',status:'completed',items:p.itemsView==='full'?items:[items[0],items[5]]}]};
        };
        message = id => ({id});
        renderImages = (body,images) => { if(images.some(image=>image.url)) visible.push(body.id); };
        openThread({id:'history'},false)
    `);
    assert.deepEqual(Array.from(run('visible')),['g','m','o','u2']);
});

test('large history retries the same cursor with a single full turn before using a marked summary', async () => {
    const {ctx} = loadPanel(true);
    const {calls,one,two} = await vm.runInContext(`(async()=>{
        const calls=[];
        rpc=async(method,p)=>{
            calls.push([p.cursor,p.itemsView,p.limit]);
            if(p.limit>1 || p.cursor==='earlier' && p.itemsView==='full')
                throw Object.assign(Error('large'),{code:-32090});
            return {data:[{id:'t',items:[]}],nextCursor:'earlier'};
        };
        const one=await turnPage('a','first');
        const two=await turnPage('a',one.nextCursor);
        return {calls,one,two};
    })()`,ctx);
    assert.deepEqual(Array.from(calls,c=>Array.from(c)),[
        ['first','full',6],['first','full',1],['earlier','full',1],['earlier','summary',1]]);
    assert.ok(!one.data[0].imagesOmitted);
    assert.equal(two.data[0].imagesOmitted,true);
});

test('switching away or losing transport does not retry a large page on the next connection',async () => {
    const {ctx} = loadPanel();
    await vm.runInContext(`(async()=>{
        let calls=0;
        rpc=async()=>{calls++;throw Object.assign(Error("large"),{code:-32090});};
        await turnPage('a',null,{stale:()=>true}).catch(()=>{});
        if(calls!==1) throw Error('retried stale page');
    })()`,ctx);
});

test('a failed generation clears its own image and row without retracting a different turn', () => {
    const {ctx} = loadPanel();
    vm.runInContext('current={id:"a"};let removed=0,cleared=0;const row={gallery:{},imageKind:"imageGeneration",imageTurn:"t",parentElement:{remove(){removed++}}};rows.set("i",row);renderImages=(body,images)=>{if(body===row&&!images.length)cleared++}',ctx);
    const failed = {id:'i',type:'imageGeneration',status:'failed',savedPath:'plot.png',result:''};
    ctx.renderItem(failed,null,'other');
    assert.equal(vm.runInContext('rows.has("i")',ctx),true);
    ctx.renderItem(failed,null,'t');
    assert.equal(vm.runInContext('!rows.has("i") && removed===1 && cleared===1',ctx),true);
});

test('a deferred image that arrives after switching conversations is discarded', async () => {
    const {ctx} = loadPanel();
    await vm.runInContext("(async()=>{current={id:'a'};let done; rpc=()=>new Promise(r=>done=r); document.createElement=()=>({isConnected:true,replaceChildren(){throw Error('stale image')}}); const card=imageCard({label:'photo',params:{threadId:'a'}},0);await Promise.resolve();current={id:'b'};done({result:'iVBORw0KGgo='});await Promise.resolve(); if(card.textContent!=='正在读取图片…') throw Error('stale update')})()",ctx);
});

test('Android Back dismisses history then expanded thread details and preserves the draft', () => {
    const {ctx, sent, element, media} = loadPanel(true);
    element('prompt').value = 'draft';
    element('threadInfo').open = true;
    assert.equal(element('chat').inert, true);
    assert.equal(ctx.window.codexBack(), true);
    assert.equal(element('historyBackdrop').hidden, true);
    assert.equal(element('chat').inert, false);
    assert.equal(element('threadInfo').open, true);
    assert.equal(ctx.window.codexBack(), true);
    assert.equal(element('threadInfo').open, false);
    assert.equal(ctx.window.codexBack(), false);
    element('historyToggle').onclick();
    assert.equal(element('historyBackdrop').onclick(), true);
    media.matches = false;
    media.change();
    assert.equal(element('history').hidden, false);
    assert.equal(ctx.window.codexBack(), false);
    assert.equal(element('prompt').value, 'draft');
    assert.deepEqual(sent, []);
});

test('viewing an original client thread and leaving never sends an approval or a turn command', async () => {
    const {ctx, sent} = loadPanel();
    await vm.runInContext(`(async () => {
        connected = true;
        const original={id:"ide",status:{type:"active",activeFlags:[]}};
        const observed = [];
        rpc = async (method) => {
            observed.push(method);
            if (method === "thread/read") return {thread:original};
            if (method === "thread/turns/list") return {data:[]};
            throw Error("Unexpected request "+method);
        };
        document.createDocumentFragment = () => ({});
        el("messages").append=()=>{};
        el("effort").add=()=>{};
        await openThread(original,false);
        if (observed.join(",") !== "thread/read,thread/turns/list") throw Error("History unexpectedly changed the thread");
        receive({id:12,method:"item/commandExecution/requestApproval",params:{threadId:"ide"}});
        receive({id:13,method:"item/fileChange/requestApproval",params:{threadId:"different"}});
        await el("disconnect").onclick();
    })()`,ctx);
    assert.deepEqual(sent,[]);
});

test('sending in another thread preserves the new-chat draft, directory, model and effort', async () => {
    const {ctx, element} = loadPanel();
    await vm.runInContext(`(async () => {
        connected = true;
        el('effort').add = () => {};
        models.set('alpha',{supportedReasoningEfforts:[{reasoningEffort:'high'}]});
        el('prompt').value = 'pending draft';
        el('cwd').value = '/home/test/new';
        el('model').value = 'alpha';
        el('effort').value = 'high';
        preferencesChanged = true;
        const original = {id:'existing',status:{type:'idle'}};
        newView(original,false);
        el('prompt').value = 'elsewhere'; controls();
        rpc = async method => method === 'turn/start' ? {turn:{id:'submitted',status:'completed'}} : {thread:original};
        await sendTurn();
        if (el('prompt').value) throw Error('Message not sent');
        newView(null,false);
    })()`,ctx);
    assert.deepEqual(['prompt','cwd','model','effort'].map(id => element(id).value),
        ['pending draft','/home/test/new','alpha','high']);
});

test('polling an active thread preserves the older cursor and does not unpin the reader', async () => {
    const {ctx,element} = loadPanel();
    const cursors = await vm.runInContext(`(async () => {
        document.createDocumentFragment = () => ({});
        const box = el('transcript');
        Object.assign(box,{scrollTop:0,scrollHeight:500,clientHeight:100});
        el('messages').append = () => {};
        el('messages').prepend = () => { box.scrollHeight += 500; box.scrollTop += 500; };
        current = {id:'ide'};
        const cursors = [];
        rpc = async (method, params) => {
            cursors.push(params.cursor);
            return {data:[],nextCursor:params.cursor ? 'second' : 'first'};
        };
        await loadTurns(current,false,view);
        box.scrollTop = 20;
        await loadTurns(current,true,view);
        await loadTurns(current,false,view,true);
        await loadTurns(current,true,view);
        return cursors;
    })()`,ctx);
    assert.deepEqual(Array.from(cursors),[null,'first',null,'second']);
    assert.equal(element('transcript').scrollTop,1020);
    assert.equal(element('jump').hidden,false);
    element('jump').onclick();
    assert.equal(element('jump').hidden,true);
});

test('a busy thread discovered just before send is followed, and the draft is not submitted', async () => {
    const {ctx,element} = loadPanel();
    const methods = await vm.runInContext(`(async () => {
        connected = true; current = {id:'ide'};
        el('prompt').value = 'my draft'; controls();
        const calls = [];
        rpc = async method => {
            calls.push(method);
            return {thread:{status:{type:'active',activeFlags:['waitingOnApproval']}}};
        };
        followThread = id => calls.push('following ' + id);
        await sendTurn();
        return calls;
    })()`,ctx);
    assert.deepEqual(Array.from(methods),['thread/read','following ide']);
    assert.equal(element('prompt').value,'my draft');
    assert.equal(element('send').disabled,true);
    assert.equal(element('reviewRequest').hidden,false);
});

test('forking after reviewing an approval never submits to the original thread', async () => {
    for (const forkId of ['ide','branch']) {
        const {ctx,element,sent} = loadPanel();
        ctx.forkId = forkId;
        const methods = await vm.runInContext(`(async () => {
            connected = resumed = threadBusy = true;
            current = {id:'ide',status:{type:'active'}};
            el('prompt').value = 'fork only'; controls();
            const calls = [];
            rpc = async (method,params) => {
                calls.push(method+' '+params.threadId);
                return {thread:{id:forkId}};
            };
            await sendTurn(true);
            return calls;
        })()`,ctx);
        assert.deepEqual(Array.from(methods),forkId === 'ide' ? ['thread/fork ide'] :
            ['thread/fork ide','thread/unsubscribe ide','turn/start branch']);
        assert.equal(element('prompt').value,forkId === 'ide' ? 'fork only' : '');
        assert.deepEqual(sent,[]);
    }
});

test('speed stays local to this conversation and model, including new turns and resumed turns', async () => {
    const {ctx,element} = loadPanel();
    ctx.confirm = () => true;
    const requests = await vm.runInContext(`(async () => {
        connected = true;
        const calls = [], thread = {id:'fresh',model:'alpha',status:{type:'idle'}};
        models.set('alpha',{serviceTiers:[{id:'priority'}]});
        models.set('other',{serviceTiers:[{id:'priority'}]});
        rpc = async (method, params) => {
            calls.push({method,params});
            return {thread,turn:{id:'ok',status:'completed'}};
        };
        el('model').value = 'alpha'; el('model').onchange();
        const send = async () => {
            el('prompt').value = 'sample'; controls(); await sendTurn();
            releaseThread(current.id);
        };
        el('speed').value = 'priority'; changeSpeed();
        await send(); await send();
        newView(thread,false);
        await send();
        el('speed').value = 'default'; changeSpeed();
        await send();
        el('speed').value = ''; changeSpeed();
        await send();
        el('speed').value = 'priority'; changeSpeed();
        el('model').value = 'other'; el('model').onchange();
        await send();
        el('speed').value = 'priority'; changeSpeed();
        newView({id:'different',model:'other'},false);
        return calls;
    })()`,ctx);
    assert.deepEqual(Array.from(requests).filter(r=>r.method==='turn/start').map(r=>r.params.serviceTierForTurn),
        ['priority','priority','priority','default',undefined,undefined]);
    assert.ok(requests.some(r=>r.method==='thread/start'));
    assert.ok(requests.some(r=>r.method==='thread/resume'));
    for (const {method,params} of requests) {
        assert.equal('serviceTier' in params,false);
        if (method !== 'turn/start') assert.equal('serviceTierForTurn' in params,false);
    }
    assert.equal(element('speed').value,'');
    assert.equal(element('speedRow').hidden,false);
});

test('model default sends the advertised effort instead of reusing high from a previous turn', async () => {
    const {ctx} = loadPanel();
    const calls = await vm.runInContext(`(async () => {
        const calls = [];
        const thread = {id:'t', model:'one',reasoningEffort:'high'};
        connected = true;
        for (const [id,effort] of [['one','low'],['two','medium'],['other','unsupported']]) {
            models.set(id,{defaultReasoningEffort:effort,
                supportedReasoningEfforts:['low','medium','high'].map(reasoningEffort=>({reasoningEffort}))});
        }
        newView(thread,false);
        rpc = async (method,params) => {
            if (method === 'turn/start') calls.push(params);
            return {thread:{...thread}};
        };
        el('effort').value = ''; el('effort').onchange();
        for (const id of ['one','two','other']) {
            if (id !== 'one') { el('model').value = id; el('model').onchange(); }
            el('prompt').value = id; controls(); await sendTurn();
            releaseThread(current.id);
        }
        return calls;
    })()`,ctx);
    assert.deepEqual(Array.from(calls,c=>[c.model,c.effort]),[['one','low'],['two','medium'],['other',undefined]]);
});

test('a resumed thread follows the other client without submitting stale overrides or losing a pending choice', async () => {
    const {ctx,element} = loadPanel();
    const calls = await vm.runInContext(`(async () => {
        connected = true;
        const calls = [];
        const other = {id:'remote',model:'next',reasoningEffort:'low'};
        for (const id of ['first','next']) models.set(id,{serviceTiers:[{id:'priority'}],
            supportedReasoningEfforts:[{reasoningEffort:'low'},{reasoningEffort:'high'}]});
        newView({id:'remote',model:'first',reasoningEffort:'high'},false);
        speed = 'priority';
        rpc = async (method,params) => {
            if (method === 'turn/start') calls.push(params);
            return {thread:{...other}};
        };
        el('prompt').value='continue'; controls(); await sendTurn();
        if (el('model').value !== 'next' || el('effort').value !== 'low' || speed) throw Error('stale settings');
        releaseThread(current.id);
        el('model').value='first'; el('model').onchange();
        el('effort').value='high'; el('effort').onchange();
        el('prompt').value='override'; controls(); await sendTurn();
        return calls;
    })()`,ctx);
    assert.deepEqual(Array.from(calls,c=>[c.model,c.effort,c.serviceTierForTurn]),
        [[undefined,undefined,undefined],['first','high',undefined]]);
    assert.equal(element('defaultModel').textContent,'跟随对话');
});

test('observer status follows remote activity and late history never overwrites a new view', async () => {
    const {ctx,element} = loadPanel();
    await vm.runInContext(`
        connected = true;
        newView({id:'remote'},false);
        el('prompt').value='keep my draft'; controls();
        const update = (type,activeFlags=[]) => receive({method:'thread/status/changed',
            params:{threadId:'remote',status:{type,activeFlags}}});
        update('active');
    `,ctx);
    assert.match(element('status').textContent,/正在回复/);
    assert.equal(element('send').disabled,true);
    assert.equal(element('stop').hidden,true);
    vm.runInContext("update('active',['waitingOnApproval'])",ctx);
    assert.equal(element('reviewRequest').hidden,false);
    assert.match(element('status').textContent,/等待.*确认/);
    await vm.runInContext(`(async () => {
        let finish;
        const late = new Promise(resolve => { finish = resolve; });
        rpc = () => late;
        update('idle');
        if (el('send').disabled || el('prompt').value !== 'keep my draft') throw Error('draft unavailable');
        newView({id:'other'},false);
        finish({thread:{id:'remote',model:'old'},data:[{items:[]}]});
        await late; await Promise.resolve();
    })()`,ctx);
    assert.equal(element('model').value,'');
    assert.equal(element('prompt').value,'');
});

test('unadvertised tiers stay hidden and cancelled cost prompts never enable acceleration', () => {
    const {ctx,element} = loadPanel();
    let confirmations = 0;
    ctx.confirm = message => { assert.match(message,/费用/); confirmations++; return false; };
    vm.runInContext(`
        connected = true; controls();
        models.set('no',{serviceTiers:[{id:'unknown'}]});
        models.set('yes',{serviceTiers:[{id:'ultrafast'},{id:'priority'}]});
        el('model').value = 'no'; el('model').onchange();
    `,ctx);
    assert.equal(element('speedRow').hidden,true);
    element('model').value = 'yes'; element('model').onchange();
    assert.equal(element('speedRow').hidden,false);
    element('speed').value = 'default'; element('speed').onchange();
    for (const value of ['priority','ultrafast']) {
        element('speed').value = value; element('speed').onchange();
        assert.equal(element('speed').value,'default');
    }
    assert.equal(confirmations,2);
    ctx.confirm = () => true;
    element('speed').value = 'priority'; element('speed').onchange();
    assert.equal(element('speed').value,'priority');
    vm.runInContext('stopClient()',ctx);
    assert.equal(element('speedRow').hidden,true);
    assert.equal(element('speed').value,'');
});

test('only the per-turn speed override is allowed through the shared bridge', () => {
    const protocol = JSON.parse(fs.readFileSync(path.join(__dirname,'../src/RemoteDesk.Codex/protocol.json'),'utf8'));
    assert.deepEqual(Object.keys(protocol).filter(key=>protocol[key].includes('serviceTierForTurn')),['turn/start']);
    assert.equal(Object.values(protocol).flat().includes('serviceTier'),false);
});

test('resolved approvals become inert even if an old click callback is still queued', async () => {
    const {ctx,sent} = loadPanel();
    await vm.runInContext(`(async () => {
        connected = resumed = threadBusy = true;
        current = {id:'ide',status:{type:'active'}};
        document.createElement = () => ({
            dataset:{},children:[],isConnected:true,
            append(...children){this.children.push(...children);},
            remove(){this.isConnected=false;}
        });
        el('approvals').append = card => el('approvals').children.push(card);
        receive({id:20,method:'item/fileChange/requestApproval',params:{threadId:'ide'}});
        const allow = el('approvals').children[0].children[3].onclick;
        receive({method:'serverRequest/resolved',params:{threadId:'ide',requestId:20}});
        await allow();
    })()`,ctx);
    assert.deepEqual(sent,[]);
});

test('an older server can load history, resume and send exactly once without experimental fields', async () => {
    const {ctx,element} = loadPanel();
    const calls = await vm.runInContext(`(async () => {
        connected = true;
        const steps = [], thread = {id:'old',status:{type:'idle'}};
        document.createDocumentFragment = () => ({});
        el('messages').append = () => {};
        rpc = async (method,params) => {
            steps.push(method + (params.includeTurns ? ':all' : params.excludeTurns ? ':compact' : ''));
            if (method === 'thread/turns/list' || params.excludeTurns) {
                const field = method + (params.excludeTurns ? '.excludeTurns' : '');
                throw Object.assign(Error(field+' requires experimentalApi capability'), {code:-32600});
            }
            return {thread,turn:{id:'one',status:'inProgress'}};
        };
        await openThread(thread,false);
        if (archived) throw Error('failed to read history');
        await loadTurns(thread,false,view,true);
        el('prompt').value = 'first message'; controls();
        await sendTurn();
        return steps;
    })()`,ctx);
    assert.deepEqual(Array.from(calls), ['thread/read','thread/turns/list','thread/read:all','thread/read:all',
        'thread/read','thread/resume:compact','thread/resume','turn/start']);
    assert.equal(element('prompt').value,'');
    assert.match(element('status').textContent,/可断开/);
});

test('a transport failure never resubmits a fork, resume or turn', async () => {
    const {ctx} = loadPanel();
    const calls = await vm.runInContext(`(async () => {
        const methods = [];
        rpc = async method => {
            methods.push(method);
            if (method === 'thread/read') return {thread:{id:'a'}};
            throw Error('timeout');
        };
        const params={threadId:'a',excludeTurns:true};
        await resumeThread(params).catch(()=>{});
        await attachThread('thread/fork',params).catch(()=>{});
        connected = resumed = true; current={id:'a'};
        el('prompt').value='do not retry'; controls();
        await sendTurn();
        return methods;
    })()`,ctx);
    assert.deepEqual(Array.from(calls),['thread/resume','thread/fork','turn/start']);
});

test('disconnecting after acknowledgement never interrupts a running remote turn', async () => {
    const {ctx,sent,element} = loadPanel();
    await vm.runInContext(`(async () => {
        connected = resumed = true; current={id:'abc'};
        startedTurn = activeTurn = 'job';
        await el('disconnect').onclick();
    })()`,ctx);
    assert.deepEqual(sent,[]);
    assert.equal(element('disconnect').disabled,true);
    assert.match(element('status').textContent,/历史对话/);
});

test('a private turn and an unacknowledged submit both warn before closing', async () => {
    for (const [scenario,warning] of [
        ["privateStdio = true; startedTurn = activeTurn = 'running'", /可能中断/],
        ["sending = awaitingTurn = true", /尚未确认/]
    ]) {
        const {ctx,sent} = loadPanel();
        let asked = '';
        ctx.confirm = text => { asked = text; return false; };
        await vm.runInContext('connected=true; '+scenario+'; el("disconnect").onclick()',ctx);
        assert.match(asked,warning);
        assert.equal(vm.runInContext('closed',ctx),false);
        assert.deepEqual(sent,[]);
    }
});

test('reopening a thread distinguishes completed, failed, interrupted and still running turns', async () => {
    const {ctx,element}=loadPanel();
    vm.runInContext(`
        connected = true;
        document.createDocumentFragment = () => ({});
        el('messages').append = () => {};
        async function readLatest(state, last, message) {
            const thread = {id:'task',status:{type:state}};
            rpc = async method => method === 'thread/read' ? {thread}
                : {data:[{status:last,error:{message},items:[]},{status:'completed',items:[]}]};
            await openThread(thread,false);
            stopFollowing();
        }
    `,ctx);
    for (const [state,last,message,expected] of [
        ['idle','completed','',/已完成/],
        ['notLoaded','failed','model requires a newer version of Codex',/更新远端 Codex/],
        ['notLoaded','interrupted','',/已中断/],
        ['active','interrupted','',/正在回复/]
    ]) {
        await ctx.readLatest(state,last,message);
        assert.match(element('status').textContent,expected);
    }
});

// A successful history refresh must be distinguishable from a second submit.
function submissionPanel() {
    const {ctx,element} = loadPanel();
    const run = script => vm.runInContext(script,ctx);
    const turns = [];
    ctx.onSubmit = () => ({turn:{id:'sent',status:'completed'}});
    ctx.readThread = id => ({thread:{id,status:{type:'idle'}}});
    ctx.submit = params => {
        turns.push({thread:params.threadId,text:params.input[0].text});
        return ctx.onSubmit();
    };
    run(`
        connected = true;
        document.createDocumentFragment = () => ({append(){}});
        el('messages').append = () => {};
        rpc = async (method,params) => {
            switch (method) {
                case 'thread/list': case 'thread/turns/list': return {data:[]};
                case 'thread/read': return readThread(params.threadId);
                case 'thread/resume': return {thread:{id:params.threadId,status:{type:'idle'}}};
                case 'thread/start': case 'thread/fork': return {thread:{id:'created',status:{type:'idle'}}};
                case 'thread/unsubscribe': return {};
                case 'turn/start': return submit(params);
                default: throw Error('Unexpected RPC '+method);
            }
        };
    `);
    function type(text) {
        element('prompt').value = text;
        element('prompt').oninput();
    }
    return {ctx,element,run,type,turns};
}

test('an unconfirmed submit stays blocked until a successful history read and an explicit retry', async () => {
    const {ctx,element,run,type,turns} = submissionPanel();
    await run("openThread({id:'a'},false)");
    type('check history first');
    ctx.onSubmit = () => { throw Error('timeout'); };
    await run('sendTurn()');
    run('controls()');
    assert.equal(element('send').disabled,true);
    assert.equal(element('prompt').value,'check history first');
    await run('sendTurn()');
    assert.equal(turns.length,1);

    ctx.readThread = () => { throw Error('offline'); };
    await run('openThread(current,false)');
    assert.equal(element('send').disabled,true);
    ctx.readThread = id => ({thread:{id,status:{type:'idle'}}});
    await run('openThread(current,false)');
    assert.equal(turns.length,1);
    assert.equal(element('prompt').value,'check history first');
    assert.equal(element('send').disabled,false);
    ctx.onSubmit = () => ({turn:{id:'retry',status:'completed'}});
    await run('sendTurn()');
    assert.deepEqual(turns,Array(2).fill({thread:'a',text:'check history first'}));
    assert.equal(element('prompt').value,'');
});

test('a matching turn/started before a lost reply consumes the draft exactly once', async () => {
    for (const finishedEarly of [false,true]) {
        const {ctx,element,run,type,turns} = submissionPanel();
        await run("openThread({id:'a'},false)");
        type('already sent');
        const finish = () => run("receive({method:'turn/completed',params:{threadId:'a',turn:{id:'job',status:'completed'}}})");
        ctx.onSubmit = () => {
            run("receive({method:'turn/started',params:{threadId:'a',turn:{id:'job',status:'inProgress'}}})");
            if (finishedEarly) finish();
            throw Error('timeout');
        };
        await run('sendTurn()');
        assert.equal(element('prompt').value,'');
        if (!finishedEarly) {
            assert.equal(element('stop').hidden,false);
            assert.equal(element('stop').disabled,false);
            finish();
        }
        assert.equal(element('stop').hidden,true);
        assert.equal(element('send').disabled,true);
        await run('sendTurn()');
        assert.equal(turns.length,1);
    }
});

test('explicit parameter rejection permits editing and preserves indentation on retry', async () => {
    const {ctx,element,run,type,turns} = submissionPanel();
    await run("openThread({id:'a'},false)");
    type('  \t\n');
    await run('sendTurn()');
    assert.equal(turns.length,0);
    type('original');
    ctx.onSubmit = () => { throw Object.assign(Error('invalid params'),{code:-32602}); };
    await run('sendTurn()');
    assert.equal(element('prompt').value,'original');
    assert.equal(element('prompt').disabled,false);
    assert.equal(element('send').disabled,false);
    const code = '\n    if valid:\n\tprint("中文")  \n';
    type(code);
    ctx.onSubmit = () => ({turn:{id:'retry',status:'completed'}});
    await run('sendTurn()');
    assert.deepEqual(turns,[{thread:'a',text:'original'},{thread:'a',text:code}]);
    assert.equal(element('prompt').value,'');
});

test('a rejected first turn restores the new-chat or fork source instead of stranding the draft', async () => {
    for (const fork of [false,true]) {
        const {ctx,element,run,type,turns} = submissionPanel();
        if (fork) run("newView({id:'original',status:{type:'active'}},false)");
        else element('cwd').value = '/work/project';
        type('unsent');
        ctx.onSubmit = () => { throw Object.assign(Error('invalid params'),{code:-32602}); };
        await run(fork ? 'sendTurn(true)' : 'sendTurn()');
        assert.deepEqual(turns,[{thread:'created',text:'unsent'}]);
        assert.equal(run('current?.id'),fork ? 'original' : undefined);
        assert.equal(element('prompt').value,'unsent');
        assert.equal(element('prompt').disabled,false);
        if (!fork) {
            assert.equal(element('cwdRow').hidden,false);
            assert.equal(element('cwd').value,'/work/project');
        }
        run('stopFollowing()');
    }
});

test('forking rebuilds lazy cards from the branch and restores the source on rejection', async () => {
    for (const rejected of [false,true]) {
        const {run,type,turns,ctx} = submissionPanel();
        run("newView({id:'original',status:{type:'active'}},false); rows.set('lazy',{}); turnCursor='source-cursor'");
        type('fork with images');
        if (rejected) ctx.onSubmit = () => { throw Object.assign(Error('rejected'),{code:-32602}); };
        const reads = [], closed = [];
        ctx.readHistory = (thread,cursor) => reads.push([thread,cursor]);
        ctx.dismiss = () => closed.push(true);
        await run(String.raw`
            const normal = rpc;
            dismissImagePreview = dismiss;
            rpc = async (method,p) => {
                if (method === 'thread/turns/list') readHistory(p.threadId,p.cursor);
                return normal(method,p);
            };
            sendTurn(true)
        `);
        assert.equal(run("rows.has('lazy')"),false);
        assert.equal(run('current.id'),rejected ? 'original' : 'created');
        assert.deepEqual(reads,rejected ? [['created',null],['original',null]] : [['created',null]]);
        assert.equal(closed.length,rejected ? 2 : 1);
        assert.deepEqual(turns,[{thread:'created',text:'fork with images'}]);
    }
});

test('a successful fork consumes the restored draft only in its source thread', async () => {
    const {run,type,turns,element} = submissionPanel();
    run("const source = {id:'a',status:{type:'active'}}; newView(source,false)");
    type('fork this');
    run("newView({id:'b'},false)");
    type('other draft');
    run('newView(source,false)');
    assert.equal(element('prompt').value,'fork this');
    await run('sendTurn(true)');
    assert.deepEqual(turns,[{thread:'created',text:'fork this'}]);
    run('newView(source,false)');
    assert.equal(element('prompt').value,'');
    run("newView({id:'b'},false)");
    assert.equal(element('prompt').value,'other draft');
});

test('a failed history read does not turn an ordinary conversation into an archive on refresh', async () => {
    const {ctx,run,element,type} = submissionPanel();
    ctx.readThread = () => { throw Error('offline'); };
    await run("openThread({id:'a'},false)");
    assert.equal(element('send').disabled,true);
    ctx.readThread = id => ({thread:{id,status:{type:'idle'}}});
    element('refresh').onclick();
    await new Promise(resolve => setImmediate(resolve));
    type('can continue');
    assert.equal(element('prompt').disabled,false);
    assert.equal(element('send').disabled,false);
    await run("openThread({id:'archived'},true)");
    assert.equal(element('prompt').disabled,true);
});

test('local filtering matches project and preview across pages, back clears it before closing history', async () => {
    const {ctx,element,sent}=loadPanel(true);
    await vm.runInContext(`
        function fixture() {
            return {dataset:{},children:[],setAttribute(){},
                get childElementCount(){ return this.children.length; },
                append(...children){this.children.push(...children);},
                replaceChildren(fragment){this.children = fragment?.children || [];}
            };
        }
        document.createElement = document.createDocumentFragment = fixture;
        Object.assign(el('threads'),fixture(),{append(fragment){this.children.push(...fragment.children);}});
        rpc = async (_,p) => p.cursor ?
            {data:[{id:'one'},{id:'two',name:'测试',preview:'Deploy now',cwd:'/tools/RemoteDesk'}]} :
            {data:[{id:'one',name:'deploy',cwd:'/other'}],nextCursor:'more'};
        showHistory(true);
        listThreads()
    `,ctx);
    const filter = element('threadFilter'), rail = element('threads');
    filter.value = 'remoteDESK   deploy';
    filter.oninput();
    assert.equal(rail.children[0].hidden,true);
    assert.match(element('moreThreads').textContent,/继续查找/);
    await vm.runInContext('listThreads(true)',ctx);
    assert.deepEqual(Array.from(rail.children,b=>b.hidden),[true,false]);
    assert.equal(element('moreThreads').hidden,true);
    assert.ok(ctx.window.codexBack());
    assert.equal(filter.value,'');
    assert.equal(rail.children[0].hidden,false);
    assert.equal(element('history').hidden,false);
    assert.ok(ctx.window.codexBack());
    assert.equal(element('history').hidden,true);
    assert.deepEqual(sent,[]);
});

test('refresh preserves older messages, pagination and scroll position and leaves drafts readable offline', async () => {
    const {run,type,element}=submissionPanel();
    await run("openThread({id:'a'},false)");
    type('unsent');
    Object.assign(element('transcript'),{scrollTop:39,scrollHeight:600,clientHeight:100});
    await run("turnCursor='older'; rows.set('history',{}); openThread(current,false)");
    assert.equal(run("rows.has('history') && turnCursor"),'older');
    assert.equal(element('transcript').scrollTop,39);
    run('stopClient()');
    assert.equal(element('prompt').disabled,false);
    assert.equal(element('prompt').readOnly,true);
    assert.equal(element('prompt').value,'unsent');
    assert.equal(element('send').disabled,true);
});

function multitaskPanel() {
    const harness = submissionPanel();
    const {run} = harness;
    run(`
        document.createElement = () => ({
            dataset:{},children:[],isConnected:true,setAttribute(){},
            append(...children){ this.children.push(...children); },
            remove(){ this.isConnected=false; }
        });
        for (const id of ['taskStrip','approvals','pendingImages']) {
            const box = el(id);
            box.append = item => box.children.push(item);
            box.replaceChildren = (...children) => { box.children = children; };
        }
        const calls = [], originalRpc = rpc;
        rpc = async (method,p) => {
            calls.push([method,p]);
            if (method === 'turn/interrupt') return {};
            if (method === 'turn/start') return {turn:{id:'turn-'+p.threadId,status:'inProgress'}};
            return originalRpc(method,p);
        };
        async function start(id) {
            await openThread({id},false);
            el('prompt').value = 'ask ' + id; controls();
            await sendTurn();
        }
        function finish(id) {
            receive({method:'turn/completed', params:{threadId:id,turn:{id:'turn-'+id,status:'completed'}}});
        }
    `);
    return harness;
}

// Keep the real server request handler, task lifecycle and dialog logic. Only
// the native transport, history reads and the handful of DOM operations are fake.
function questionPanel() {
    const panel = multitaskPanel(), {ctx,run,element} = panel;
    const responses = [];
    ctx.TextEncoder = TextEncoder;
    ctx.capture = msg => responses.push(structuredClone(msg));
    run('transport = async msg => capture(msg)');
    const dialog = Object.assign(element('questions'),{
        open:false, showModal(){this.open=true;}, close(){this.open=false;}
    });
    const cards = element('approvals'), body = element('questionsBody');
    for (const box of [body,cards]) {
        box.append = child => {
            box.children.push(child);
            child.remove = () => {
                child.isConnected = false;
                box.children = box.children.filter(item => item !== child);
            };
        };
        box.replaceChildren = () => { for (const child of box.children) child.remove(); };
    }
    const ask = (id=0, questions=[{id:'note',question:'说明原因'}], threadId='a') => {
        ctx.incoming = {id,method:'item/tool/requestUserInput',params:{
            threadId,turnId:'turn-'+threadId,itemId:'item-'+id,questions
        }};
        run('receive(incoming)');
    };
    const field = i => body.children[i].children;
    const input = i => field(i).find(n => n.className==='answerText');
    const option = (i,j) => field(i).filter(n => n.className==='answerOption')[j].children[0];
    const select = (i,j) => {const radio=option(i,j); radio.checked=true; radio.onchange();};
    const typeAnswer = (i,text) => {const box=input(i); box.value=text; box.oninput();};
    return {...panel,dialog,cards,ask,select,option,input,typeAnswer,responses,
        open:() => cards.children[0].openQuestions(),submit:element('questionsSubmit')};
}

test('tool questions require every answer and submit the original numeric zero id exactly once', async () => {
    const p = questionPanel();
    await p.run("start('a')");
    p.type('留给下一轮的草稿');
    const options = [{label:'甲',description:'方案 A'},{label:'乙',description:'方案 B'}];
    p.ask(0,[{id:'choice',header:'方案',question:'选哪个？',options},
        {id:'extra',question:'自填或选择',isOther:true,options},
        {id:'reason',question:'补充原因',options:null}]);
    p.open();
    assert.equal(p.submit.disabled,true);
    p.select(0,1);
    p.select(1,0);
    p.typeAnswer(1,'另一种方案');
    assert.equal(p.option(1,0).checked,false);
    p.typeAnswer(2,'  ');
    await p.submit.onclick();
    assert.deepEqual(p.responses,[]);
    p.typeAnswer(2,'第一行\n第二行');
    assert.equal(p.submit.disabled,false);
    const send = p.submit.onclick;
    await Promise.all([send(),send()]);
    assert.equal(p.dialog.open,false);
    assert.equal(p.cards.children.length,0);
    assert.deepEqual(p.responses,[{id:0,result:{answers:{
        choice:{answers:['乙']},extra:{answers:['另一种方案']},reason:{answers:['第一行\n第二行']}
    }}}]);
    p.run('receive(incoming)');
    assert.equal(p.cards.children.length,0);
    assert.equal(p.element('prompt').value,'留给下一轮的草稿');
    assert.equal(p.run("calls.filter(([m])=>m==='turn/start').length"),1);
});

test('resolved or completed questions cannot be answered by a queued click or a replay', async () => {
    for (const end of ['resolved','completed']) {
        const p = questionPanel();
        await p.run("start('a')");
        p.ask('0'); p.open(); p.typeAnswer(0,'stale');
        const send = p.submit.onclick;
        p.run("receive({method:'serverRequest/resolved',params:{threadId:'a',requestId:0}})");
        assert.equal(p.dialog.open,true); // Numeric 0 and string "0" are distinct RPC IDs.
        p.run(end==='resolved' ? "receive({method:'serverRequest/resolved',params:{threadId:'a',requestId:'0'}})" : "finish('a')");
        assert.equal(p.dialog.open,false);
        await send();
        p.run('receive(incoming)');
        assert.equal(p.cards.children.length,0);
        assert.deepEqual(p.responses,[]);
    }
});

test('background questions keep ordinary drafts across views but never restore secret input', async () => {
    const p = questionPanel();
    await p.run("start('a')");
    await p.run("start('b')");
    p.ask('form',[{id:'note',question:'说明'},{id:'private',question:'保密回答',isSecret:true}]);
    assert.equal(p.cards.children.length,0);
    assert.equal(p.run("taskLabel(tasks.get('a'))"),'待回答');
    await p.run("openThread({id:'a'},false)");
    p.open();
    assert.equal(p.input(1).type,'password');
    p.typeAnswer(0,'回答草稿'); p.typeAnswer(1,'synthetic-only');
    const stale = p.submit.onclick;
    assert.equal(p.ctx.window.codexBack(),true);
    assert.equal(p.dialog.open,false);
    await p.run("openThread({id:'b'},false)");
    await p.run("openThread({id:'a'},false)");
    p.open();
    assert.equal(p.input(0).value,'回答草稿');
    assert.equal(p.input(1).value,'');
    assert.equal(p.submit.disabled,true);
    p.typeAnswer(1,'new-test-answer');
    await stale();
    assert.deepEqual(p.responses,[]);
    await p.submit.onclick();
    assert.deepEqual(p.responses,[{id:'form',result:{answers:{
        note:{answers:['回答草稿']},private:{answers:['new-test-answer']}
    }}}]);
});

test('reopening the same card invalidates stale submit handlers, including a discarded secret',async () => {
    const p = questionPanel();
    await p.run("start('a')");
    p.ask('private',[{id:'code',question:'输入测试值',isSecret:true}]);
    p.open(); p.typeAnswer(0,'discarded');
    const stale = p.submit.onclick;
    p.element('questionsLater').onclick();
    p.open();
    assert.equal(p.input(0).value,'');
    p.typeAnswer(0,'replacement');
    await stale();
    assert.equal(p.dialog.open,true);
    assert.deepEqual(p.responses,[]);
    await p.submit.onclick();
    assert.deepEqual(p.responses,[{id:'private',result:{answers:{code:{answers:['replacement']}}}}]);
});

test('observing an IDE question stays read-only until an explicit join receives a live request',async t => {
    const p = questionPanel();
    t.after(() => p.run('stopFollowing()'));
    p.ctx.readThread = id => ({thread:{id,status:{type:'active',activeFlags:['waitingOnUserInput']}}});
    await p.run("openThread({id:'ide'},false)");
    p.ask('external',undefined,'ide');
    assert.equal(p.cards.children.length,0);
    assert.equal(p.element('reviewRequest').hidden,false);
    assert.equal(p.element('fork').hidden,true);
    assert.equal(p.run("calls.some(([m])=>m==='thread/resume')"),false);
    await p.element('reviewRequest').onclick();
    assert.equal(p.cards.children.length,0); // activeFlags alone are not a question.
    assert.equal(p.run("calls.filter(([m])=>m==='thread/resume').length"),1);
    p.ask('external',undefined,'ide');
    assert.equal(p.dialog.open,true);
    p.typeAnswer(0,'继续');
    await p.submit.onclick();
    assert.deepEqual(p.responses,[{id:'external',result:{answers:{note:{answers:['继续']}}}}]);
    assert.equal(p.run("calls.some(([m])=>m==='turn/start')"),false);
});

test('refreshing an idle conversation dismisses outstanding requests and releases the joined thread',async t => {
    const p = questionPanel();
    t.after(() => p.run('stopFollowing()'));
    p.ctx.readThread = id => ({thread:{id,status:{type:'active',activeFlags:['waitingOnApproval']}}});
    await p.run("openThread({id:'a'},false)");
    await p.element('reviewRequest').onclick();
    p.run("receive({id:70,method:'item/fileChange/requestApproval',params:{threadId:'a'}})");
    const allow = p.cards.children[0].children[3].onclick;
    p.ask(71);
    p.cards.children[1].openQuestions();
    p.typeAnswer(0,'obsolete');
    const submit = p.submit.onclick;
    p.ctx.readThread = id => ({thread:{id,status:{type:'idle'}}});
    await p.run('openThread(current,false)');
    await allow();
    await submit();
    assert.deepEqual(p.responses,[]);
    assert.equal(p.dialog.open,false);
    assert.equal(p.cards.children.length,0);
    assert.equal(p.run("calls.filter(([m])=>m==='thread/unsubscribe').length"),1);
});

test('refresh retires the old approval but keeps the active turn approval',async t => {
    const p = questionPanel();
    t.after(() => p.run('stopFollowing()'));
    p.ctx.readThread = id => ({thread:{id,status:{type:'active',activeFlags:['waitingOnApproval']}}});
    await p.run("openThread({id:'a'},false)");
    await p.element('reviewRequest').onclick();
    p.run(`
        const request = (id,turnId) => receive({id,method:'item/commandExecution/requestApproval',params:{threadId:'a',turnId}});
        request(70,'old');
        request(71,'latest');
        turnPage = async () => ({data:[{id:'latest',status:'inProgress'},{id:'old',status:'completed'}]});
    `);
    const allow = p.cards.children[0].children[3].onclick;
    await p.run('openThread(current,false)');
    await allow();
    assert.deepEqual(p.responses,[]);
    assert.equal(p.cards.children.length,1);
    await p.cards.children[0].children[2].onclick();
    assert.deepEqual(p.responses,[{id:71,result:{decision:'decline'}}]);
});

for (const mode of ['refresh','poll']) {
    test(mode + ' preserves a new live approval arriving after an idle status read', async () => {
        const p = questionPanel();
        let poll;
        p.ctx.setTimeout = callback => { poll = callback; return 1; };
        p.ctx.clearTimeout = () => { poll = null; };
        p.ctx.readThread = id => ({thread:{id,status:{type:'active',activeFlags:['waitingOnApproval']}}});
        await p.run("openThread({id:'a'},false)");
        await p.element('reviewRequest').onclick();
        p.type('next message');
        p.ctx.readThread = id => ({thread:{id,status:{type:'idle'}}});
        p.run(`
            receive({id:70,method:'item/fileChange/requestApproval',params:{threadId:'a',turnId:'old'}});
            turnPage = async () => {
                receive({id:71,method:'item/commandExecution/requestApproval',params:{threadId:'a',turnId:'next'}});
                return {data:[{id:'next',status:'inProgress'},{id:'old',status:'completed'}]};
            };
        `);
        if (mode === 'refresh') await p.run('openThread(current,false)');
        else await poll();
        assert.equal(p.cards.children.length,1);
        assert.equal(p.cards.children[0].request.id,71);
        assert.equal(p.element('send').disabled,true);
        assert.equal(p.run("calls.some(([m])=>m==='thread/unsubscribe')"),false);
        await p.cards.children[0].children[2].onclick();
        assert.deepEqual(p.responses,[{id:71,result:{decision:'decline'}}]);
        // Stale inProgress history alone must not block a draft.
        p.run("turnPage = async () => ({data:[{id:'next',status:'inProgress'}]})");
        await poll();
        assert.equal(p.element('send').disabled,false);
        assert.equal(p.element('prompt').value,'next message');
        assert.equal(p.run("calls.filter(([m])=>m==='thread/unsubscribe').length"),1);
    });
}

test('polling a newer turn closes the async question from an interrupted turn',async t => {
    const p = questionPanel();
    t.after(() => p.run('stopFollowing()'));
    p.ctx.readThread = id => ({thread:{id,status:{type:'active'}}});
    await p.run(`
        renderItem = () => {};
        turnPage = async () => ({data:[{id:'old',status:'inProgress',items:[
            {id:'q',type:'agentMessage',delivery:'async',text:'颜色？'}
        ]}]});
        openThread({id:'a'},false)
    `);
    p.open();
    p.typeAnswer(0,'蓝色');
    const submit = p.submit.onclick;
    await p.run(`
        turnPage = async () => ({data:[{id:'new',status:'inProgress'},{id:'old',status:'interrupted'}]});
        loadTurns(current,false,view,true)
    `);
    assert.equal(p.dialog.open,false);
    assert.equal(p.cards.children.length,0);
    await submit();
    assert.equal(p.run("calls.some(([m])=>m==='turn/steer'||m==='thread/resume')"),false);
});

test('questions arriving before the turn acknowledgement survive switching and are never resubmitted on a lost reply',async () => {
    const p = questionPanel();
    p.ctx.early = () => p.ask('early');
    await p.run(`
        const saved = rpc;
        rpc = async (method,params) => {
            if (method==='turn/start') early();
            return saved(method,params);
        };
        start('a')
    `);
    assert.equal(p.run("tasks.get('a').approvals.size"),1);
    await p.run("openThread({id:'b'},false)");
    await p.run("openThread({id:'a'},false)");
    p.open(); p.typeAnswer(0,'ok');
    p.run("transport = async msg => {capture(msg); throw Error('offline');}");
    const send = p.submit.onclick;
    await send();
    assert.match(p.element('status').textContent,/未确认/);
    await send();
    p.run('receive(incoming)');
    assert.equal(p.cards.children.length,0);
    assert.deepEqual(p.responses,[{id:'early',result:{answers:{note:{answers:['ok']}}}}]);
});

test('a recovered question needs explicit rejoining and a fresh server request before or after resume', async () => {
    for (const before of [true,false]) {
        const p = questionPanel();
        await p.run("start('a')");
        p.ask(); p.open(); p.typeAnswer(0,'obsolete');
        const stale = p.submit.onclick;
        p.ctx.replay = () => p.ask();
        p.ctx.before = before;
        await p.run(`
            beginReconnect(1,4);
            const saved=rpc;
            rpc = async (method,p) => {
                if(method==='thread/read')return {thread:{id:'a',status:{type:'active',activeFlags:['waitingOnUserInput']}}};
                if(method==='thread/turns/list')return {data:[{id:'turn-a',status:'inProgress',items:[]}]};
                if(method==='model/list')return {data:[]};
                if(method==='thread/resume'){
                    if(before) replay();
                    return {thread:current};
                }
                return saved(method,p);
            };
            connected=true; restoreConnection(connectionEpoch)
        `);
        p.run('stopFollowing()');
        assert.equal(p.dialog.open,false);
        assert.equal(p.element('reviewRequest').hidden,false);
        assert.equal(p.cards.children.length,0);
        await p.element('reviewRequest').onclick();
        if (!before) p.ask();
        assert.equal(p.dialog.open,true);
        assert.equal(p.input(0).value,'');
        p.typeAnswer(0,'new');
        await stale();
        assert.deepEqual(p.responses,[]);
        await p.submit.onclick();
        assert.deepEqual(p.responses,[{id:0,result:{answers:{note:{answers:['new']}}}}]);
    }
});

test('an async Codex question steers its originating turn only once, even after a replay', async () => {
    const p = questionPanel();
    await p.run("start('a')");
    p.run(`
        const promptItem = {type:'agentMessage', id:'qa', delivery:'async', questions:[
            {title:'界面',options:['安卓','电脑']},{title:'颜色',options:null}
        ]};
        const savedRpc = rpc;
        rpc = async (method,params) => {
            if(method !== 'turn/steer') return savedRpc(method,params);
            calls.push([method,params]);
            return {turnId:'turn-a'};
        };
        showAsyncQuestion(promptItem,'turn-a');
    `);
    p.open(); p.select(0,0); p.typeAnswer(1,'浅蓝色');
    p.run("showAsyncQuestion(promptItem,'turn-a')");
    assert.equal(p.dialog.open,true);
    const send = p.submit.onclick;
    await Promise.all([send(),send()]);
    p.run("showAsyncQuestion(promptItem,'turn-a')");
    assert.equal(p.cards.children.length,0);
    assert.deepEqual(structuredClone(p.run("calls.filter(([m])=>m==='turn/steer')")),[
        ['turn/steer',{threadId:'a',expectedTurnId:'turn-a',
            input:[{type:'text',text:'界面\n安卓\n\n颜色\n浅蓝色',text_elements:[]}]}]
    ]);
    assert.equal(p.run("calls.filter(([m])=>m==='turn/start').length"),1);
    assert.deepEqual(p.responses,[]);
});

test('a turn finishing during async answer attachment never receives a stale steer or a new turn',async () => {
    const p = questionPanel();
    await p.run(`
        const old = rpc;
        rpc = async (method,params) => {
            if(method==='thread/read')return {thread:{id:'a',status:{type:'active',activeFlags:[]}}};
            if(method==='thread/turns/list')return {data:[{id:'turn-a',status:'inProgress',items:[
                {type:'agentMessage',id:'qa',delivery:'async',text:'颜色？'}
            ]}]};
            if(method==='thread/resume'){finish('a');return {};}
            return old(method,params);
        };
        renderItem = () => {};
        openThread({id:'a'},false)
    `);
    assert.equal(p.cards.children.length,1);
    assert.equal(p.run('resumed'),false);
    p.open(); p.typeAnswer(0,'蓝色');
    await p.submit.onclick();
    assert.equal(p.cards.children.length,0);
    assert.equal(p.run("calls.some(([m])=>m==='turn/steer'||m==='turn/start')"),false);
    assert.equal(p.element('reviewRequest').hidden,true);
});

test('running conversations isolate background output, approvals, drafts and interrupts', async () => {
    const {run,type,element} = multitaskPanel();
    await run("start('a')");
    type('draft A');
    assert.equal(element('newChat').disabled,false);
    await run("start('b')");
    type('draft B');
    run(`
        receive({method:'item/agentMessage/delta',params:{threadId:'a',turnId:'turn-a',itemId:'answer-a',delta:'first'}});
        receive({method:'item/agentMessage/delta',params:{threadId:'a',turnId:'turn-a',itemId:'answer-a',delta:' reply'}});
        receive({id:75,method:'item/fileChange/requestApproval',params:{threadId:'a',turnId:'turn-a'}});
    `);
    assert.equal(run('tasks.size'),2);
    assert.equal(run("queuedItems.has('answer-a')"),false);
    assert.equal(run("taskLabel(tasks.get('a'))"),'待确认');
    assert.equal(element('approvals').children.length,0);
    assert.equal(element('prompt').value,'draft B');
    assert.equal(run("calls.filter(([m])=>m==='thread/unsubscribe').length"),0);
    await run(`
        let painted;
        message = (id,kind,text) => { painted = text; };
        openThread({id:'a'},false)
    `);
    assert.equal(run('painted'),'first reply');
    assert.equal(element('prompt').value,'draft A');
    assert.equal(element('approvals').children.length,1);
    await run("el('stop').onclick()");
    assert.equal(run("calls.find(([m])=>m==='turn/interrupt')[1].turnId"),'turn-a');
    run("finish('b')");
    assert.equal(run('activeTurn'),'turn-a');
    assert.equal(run('resumed'),true);
    assert.equal(run("taskLabel(tasks.get('b'))"),'已完成');
    assert.equal(element('approvals').children.length,1);
    run("finish('a')");
    await run("openThread({id:'b'},false)");
    assert.equal(element('prompt').value,'draft B');
    assert.equal(run('tasks.size'),0);
    assert.equal(run("calls.filter(([m])=>m==='turn/start').length"),2);
});

test('reconnect invalidates approvals and restores only the same remote turn without replaying a write', async () => {
    for (const latest of ['turn-a','unrelated']) {
        const {ctx,run,type,element}=multitaskPanel();
        ctx.latest=latest;
        await run("start('a')");
        type('not sent');
        await run(`
            receive({id:78,method:'item/fileChange/requestApproval',params:{threadId:'a',turnId:'turn-a'}});
            const stale = el('approvals').children[0].children[3].onclick;
            Object.assign(el('transcript'),{scrollHeight:800,clientHeight:300,scrollTop:143});
            rows.set('old',{}); turnCursor='kept';
            beginReconnect(1,4);
            const saved = rpc;
            rpc = async (method,p) => {
                if (method === 'thread/read') return {thread:{id:'a',status:{type:'active'}}};
                if (method === 'thread/turns/list') return {data:[{id:latest,status:'inProgress',items:[]}]};
                if (method === 'model/list') return {data:[]};
                return saved(method,p);
            };
            connected=true;
            restoreConnection(connectionEpoch)
        `);
        await run("stopFollowing(); stale()");
        assert.equal(element('approvals').children.length,0);
        assert.equal(element('prompt').value,'not sent');
        assert.equal(element('transcript').scrollTop,143);
        assert.equal(run('turnCursor'),'kept');
        assert.equal(run("taskLabel(tasks.get('a'))"),'进行中');
        assert.equal(element('stop').hidden,latest !== 'turn-a');
        assert.equal(run("calls.filter(([m])=>m==='turn/start').length"),1);
        assert.equal(run("calls.filter(([m])=>m==='thread/resume').length"),1);
        assert.equal(run("calls.filter(([m])=>m==='turn/interrupt').length"),0);
    }
});

test('unconfirmed send is not cleared by an automatic reconnect or an HTTP AbortError', async () => {
    const {run,type,element,turns,ctx} = submissionPanel();
    await run("openThread({id:'a'},false)");
    type('keep this message');
    ctx.onSubmit = () => { throw Object.assign(Error('timeout'),{name:'AbortError',code:20}); };
    await run('sendTurn()');
    await run("beginReconnect(1,4); connected=true; openThread(current,false,true)");
    assert.equal(element('retryRead').hidden,false);
    assert.equal(element('send').disabled,true);
    assert.equal(element('prompt').value,'keep this message');
    assert.equal(turns.length,1);
});

test('only a freshly replayed approval can answer once after explicitly rejoining a recovered turn', async () => {
    for (const beforeReply of [true,false]) {
        const {run,ctx,element} = multitaskPanel();
        ctx.beforeReply = beforeReply;
        await run("start('a')");
        await run(`
            const answers = [];
            transport = async msg => { answers.push(msg); };
            const approval = command => ({id:48,method:'item/commandExecution/requestApproval',
                params:{threadId:'a',turnId:'turn-a',command}});
            receive(approval('old'));
            const stale = el('approvals').children[0].children[3].onclick;
            beginReconnect(1,4);
            const normal = rpc;
            rpc = async (method,p) => {
                if (method === 'thread/read')
                    return {thread:{id:'a',status:{type:'active',activeFlags:['waitingOnApproval']}}};
                if (method === 'thread/turns/list') return {data:[{id:'turn-a',status:'inProgress',items:[]}]};
                if (method === 'model/list') return {data:[]};
                if (method === 'thread/resume') {
                    if (beforeReply) receive(approval('new'));
                    return {thread:current};
                }
                return normal(method,p);
            };
            connected = true;
            restoreConnection(connectionEpoch)
        `);
        run('stopFollowing()');
        assert.equal(element('approvals').children.length,0);
        assert.equal(element('reviewRequest').hidden,false);
        await run("el('reviewRequest').onclick()");
        if (!beforeReply) run("receive(approval('new'))");
        assert.equal(element('approvals').children.length,1);
        await run('stale()');
        assert.equal(run('answers.length'),0);
        const choose = element('approvals').children[0].children[beforeReply ? 3 : 2].onclick;
        await choose();
        await choose();
        assert.equal(run('answers.length'),1);
        assert.equal(run('answers[0].id'),48);
        assert.equal(run('answers[0].result.decision'),beforeReply ? 'accept' : 'decline');
    }
});

test('late notifications from finished history cannot acknowledge a pending image message', async () => {
    for (const disconnect of [false,true]) for (const terminal of ['completed','failed','interrupted']) {
        const {run,ctx,element,type} = multitaskPanel();
        ctx.disconnect = disconnect;
        ctx.terminal = terminal;
        await run(`
            const normal = rpc;
            let submissions = 0;
            rpc = async (method,p) => {
                if (method === 'thread/turns/list') return {data:[{id:'previous',status:terminal,items:[]}]};
                if (method === 'turn/start') {
                    ++submissions;
                    receive({method:'turn/started',params:{threadId:'a',turn:{id:'previous',status:'inProgress'}}});
                    receive({method:'turn/completed',params:{threadId:'a',turn:{id:'previous',status:terminal}}});
                    if (disconnect) beginReconnect(1,4);
                    throw Error('missing response');
                }
                return normal(method,p);
            };
            openThread({id:'a'},false)
        `);
        run("attachments.restore([{url:'data:image/png;base64,AA==',width:1,height:1}])");
        type('a new message');
        await run('sendTurn()');
        if (disconnect) await run("connected=true;openThread(current,false,true)");
        assert.equal(element('prompt').value,'a new message');
        assert.equal(run('attachments.count'),1);
        assert.equal(run("unconfirmed.has('a')"),true);
        assert.equal(element('send').disabled,true);
        assert.equal(element('retryRead').hidden,false);
        assert.equal(run('submissions'),1);
    }
});

test('image-only drafts stay in their own conversation and are cleared only on accepted send', async () => {
    const {run,element} = multitaskPanel();
    await run("openThread({id:'a'},false)");
    run(`attachments.restore([{url:'data:image/png;base64,AA==',width:1,height:1}]); controls();`);
    assert.equal(element('send').disabled,false);
    await run("openThread({id:'b'},false)");
    assert.equal(run('attachments.count'),0);
    await run("openThread({id:'a'},false)");
    assert.equal(run('attachments.count'),1);
    await run("models.set('text',{inputModalities:['text']}); el('model').value='text'; sendTurn()");
    assert.equal(run("calls.some(([m])=>m==='turn/start')"),false);
    assert.match(element('status').textContent,/不支持图片/);
    await run("el('model').value=''; sendTurn()");
    assert.equal(run("calls.find(([m])=>m==='turn/start')[1].input[0].type"),'image');
    assert.equal(run('attachments.count'),0);
});

test('a delayed interrupt only disables the stop button for the requested turn', async () => {
    const {run,element}=multitaskPanel();
    await run("start('a')");
    run(`
        let acknowledge;
        const normal = rpc;
        rpc = (method,p) => method === 'turn/interrupt' && p.threadId === 'a'
            ? new Promise(resolve => {acknowledge = resolve;}) : normal(method,p);
        const stopping = el('stop').onclick();
    `);
    assert.equal(element('stop').disabled,true);
    await run("start('b')");
    assert.equal(element('stop').disabled,false);
    await run("el('stop').onclick()");
    assert.equal(run("calls.find(([m])=>m==='turn/interrupt')[1].turnId"),'turn-b');
    await run("openThread({id:'a'},false)");
    assert.equal(element('stop').disabled,true);
    await run('acknowledge({}); stopping');
    assert.equal(element('stop').disabled,false);
});

test('network approval shows destination and only offers allowed one-time choices', async () => {
    const {run,element}=multitaskPanel();
    await run("start('a')");
    run(`
        const decisions = [];
        transport = async msg => decisions.push(msg.result.decision);
        const params = {threadId:'a',turnId:'turn-a',networkApprovalContext:{host:'example.test',protocol:'https'},
            availableDecisions:['decline','acceptForSession']};
        receive({id:4,method:'item/commandExecution/requestApproval',params});
    `);
    const card = element('approvals').children[0];
    assert.match(card.children[0].textContent,/网络/);
    assert.match(card.children[1].textContent,/example\.test/);
    assert.match(card.children[1].textContent,/https/);
    assert.equal(card.children.length,3);
    await card.children[2].onclick();
    assert.deepEqual(Array.from(run('decisions')),['decline']);
});

test('reconnecting after more than one page of new turns bridges the gap in order without losing the older cursor', async () => {
    const {run,type,element}=multitaskPanel();
    await run(`
        const normal = rpc, pages = [];
        let refreshed = false;
        const turn = i => ({id:'t'+i,status:'completed',items:[{type:'agentMessage',id:'m'+i,text:'answer '+i}]});
        rpc = async (method,p) => {
            if (method !== 'thread/turns/list') return normal(method,p);
            pages.push(p.cursor);
            if (!refreshed) return {data:[turn(1)],nextCursor:'before-one'};
            if (!p.cursor) return {data:Array.from({length:12},(_,i)=>turn(14-i)),nextCursor:'gap'};
            if (p.cursor === 'gap') return {data:[turn(2),turn(1),turn(0)],nextCursor:null};
            throw Error('Unexpected page');
        };
        message = (id,kind,text) => {const row={mdSource:text};rows.set(id,row);return row;};
        openThread({id:'a'},false)
    `);
    type('still writing');
    await run("refreshed=true; beginReconnect(1,4);connected=true;restoreConnection(connectionEpoch)");
    assert.deepEqual(Array.from(run("pages")),[null,null,'gap']);
    assert.deepEqual(Array.from(run("[...rows.keys()]")),Array.from({length:14},(_,i)=>'m'+(i+1)));
    assert.equal(run('turnCursor'),'before-one');
    assert.equal(element('prompt').value,'still writing');
});

test('a silent SSH connection times out only before handshake and stale timers cannot close a new wire', () => {
    const {ctx,element}=loadPanel();
    ctx.CodexWire=Wire;
    ctx.hello=hello.toString('base64');
    const run=script=>vm.runInContext(script,ctx);
    run(`
        const timers = new Map();
        let closes=0, timerId=0;
        setTimeout=(fn,ms)=>{timers.set(++timerId,{fn,ms});return timerId;};
        clearTimeout=id=>timers.delete(id);
        closeTransport=()=>{closes++;};
        initialize=()=>{connected=true;initializedOnce=true;};
        connectWire('test','test-key',()=>{});
    `);
    assert.equal(run('timers.size'),1);
    run("const first=timers.get(timerId);wire.push(hello)");
    assert.equal(run('timers.size'),0);
    run("first.fn();beginReconnect(1,4);connectWire('test','test-key',()=>{})");
    assert.equal(run('closes'),0);
    run("const old=timers.get(timerId);beginReconnect(2,4);connectWire('test','test-key',()=>{});old.fn()");
    assert.equal(run('closes'),0);
    assert.equal(run('timers.size'),1);
    assert.equal(run('timers.get(timerId).ms < first.ms'),true);
    run("timers.get(timerId).fn()");
    assert.equal(run('closes'),1);
    assert.match(element('status').textContent,/超时/);
});

test('completion before the start response cannot unsubscribe an unrelated pending turn', async () => {
    for (const earlier of ['old','turn-a']) {
        const {run,ctx,element}=multitaskPanel();
        ctx.earlier = earlier;
        await run(`
            const normal = rpc;
            rpc = (method,p) => {
                if (method === 'turn/start') {
                    receive({method:'turn/started',params:{threadId:'a',turn:{id:earlier,status:'inProgress'}}});
                    receive({method:'turn/completed',params:{threadId:'a',turn:{id:earlier,status:'completed'}}});
                }
                return normal(method,p);
            };
            start('a')
        `);
        if (earlier !== 'turn-a') {
            assert.equal(run("calls.filter(([m])=>m==='thread/unsubscribe').length"),0);
            assert.equal(run("resumed"),true);
            run("finish('a')");
        }
        assert.equal(run("calls.filter(([m])=>m==='thread/unsubscribe').length"),1);
        assert.equal(run("tasks.size"),0);
        assert.equal(element('stop').hidden,true);
    }
});

test('dropping the connection during a new or forked turn never resurrects its old image draft', async () => {
    for (const fork of [false,true]) for (const started of [true,false]) {
        const {run,ctx,type,element}=multitaskPanel();
        ctx.fork = fork;
        ctx.started = started;
        run(`
            const origin = fork ? {id:'original',status:{type:'active'}} : null;
            newView(origin,false);
            attachments.restore([{url:'data:image/png;base64,AA==',width:1,height:1}]);
        `);
        type('picture');
        run("newView({id:'other'},false); newView(origin,false)");
        assert.equal(element('prompt').value,'picture');
        assert.equal(run('attachments.count'),1);
        await run(`
            const normal = rpc;
            rpc = async (method,p) => {
                if (method !== 'turn/start') return normal(method,p);
                if (started) receive({method:'turn/started',params:{threadId:'created',turn:{id:'t',status:'inProgress'}}});
                beginReconnect(1,4);
                throw Error('closed');
            };
            sendTurn(fork)
        `);
        assert.equal(run("current.id"),'created');
        assert.equal(run('attachments.count'),started ? 0 : 1);
        assert.equal(run('unconfirmed.has(current.id)'),!started);
        run('connected=true; newView(origin,false)');
        assert.equal(element('prompt').value,'');
        assert.equal(run('attachments.count'),0);
        run("newView({id:'created'},false); clearTimeout(detachedTimer)");
        assert.equal(element('prompt').value,started ? '' : 'picture');
        assert.equal(run('attachments.count'),started ? 0 : 1);
    }
});

test('a background completion supplies the final text even when the history page still has only a prefix', async () => {
    const {run,element}=multitaskPanel();
    await run("start('a')");
    await run("start('b')");
    await run(`
        const finalItem = {type:'agentMessage',id:'a1',text:'long final answer'};
        receive({method:'item/agentMessage/delta',params:{threadId:'a',turnId:'turn-a',itemId:'a1',delta:'long'}});
        receive({method:'turn/completed',params:{threadId:'a',turn:{id:'turn-a',status:'completed',items:[finalItem]}}});
        const normal = rpc;
        rpc = async (method,p) => method === 'thread/turns/list'
            ? {data:[{id:'turn-a',status:'inProgress',items:[{...finalItem,text:'long'}]}]} : normal(method,p);
        message = (id,kind,text) => {
            const row = {mdSource:text};
            rows.set(id,row);
            return row;
        };
        openThread({id:'a'},false)
    `);
    assert.equal(run("rows.get('a1').mdSource"),'long final answer');
    assert.match(element('status').textContent,/已完成/);
    assert.equal(run("tasks.has('a')"),false);
    assert.equal(run("tasks.get('b').turnId"),'turn-b');
});

async function generationPanel() {
    const panel = multitaskPanel(), {run} = panel;
    await run("start('a')");
    await run("start('b')");
    run(`
        const png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=';
        const slot = {type:'imageGeneration',id:'plot',savedPath:'/work/plot.png'};
        const live = {...slot,result:png,fileId:'one',imageRef:{turnId:'turn-a',itemId:'plot',index:0,sourceKey:'first'}};
        const history = {id:'turn-a', status:'completed', items:[slot]};
        const notify = (item,turnId='turn-a',threadId='a') =>
            receive({method:'item/completed',params:{threadId,turnId,item}});
        const complete = (...items) =>
            receive({method:'turn/completed',params:{threadId:'a',turn:{id:'turn-a',status:'completed',items}}});
        const normal = rpc, paths = [];
        rpc = async (method,p) => method === 'thread/turns/list' ? {data:[history]} : normal(method,p);
        requestImagePreview = path => paths.push(path);
        // Keep the real gallery and lazy cards. No remote reads or browser decoder.
        globalThis.IntersectionObserver = class { observe(){} unobserve(){} disconnect(){} };
        const make = document.createElement;
        document.createElement = () => ({
            ...make(),
            append(...nodes) {
                for (const n of nodes) if (typeof n === 'object') n.parentElement = this;
                this.children.push(...nodes);
            },
            replaceWith(node) {
                const siblings = this.parentElement.children;
                siblings[siblings.indexOf(this)] = node;
                node.parentElement = this.parentElement;
                this.remove();
            },
            replaceChildren(...nodes) { this.children = []; this.append(...nodes); },
            get firstElementChild() { return this.children[0]; }
        });
        message = (id,kind,text) => {
            const row = rows.get(id) || {after(){}};
            row.mdSource = text;
            rows.set(id,row);
            return row;
        };
        const card = () => rows.get('plot')?.gallery?.firstElementChild;
    `);
    return panel;
}

test('Windows path to file URI changes still match the background generation in history', async () => {
    const {run} = await generationPanel();
    run("live.savedPath='C:/work/plot.png'; slot.savedPath='file:///c:/work/plot.png'; notify(live); complete(slot)");
    await run("openThread({id:'a'},false)");
    assert.equal(run("card().imageSource.url === 'data:image/png;base64,' + png"),true);
    assert.equal(run("paths.length"),0);
});

test('restoring a completed generation keeps its manual input previews separate from the result', async () => {
    const {run} = await generationPanel();
    run(`slot.inputImages=[{path:'/work/source.png'}, {path:'/work/source.png'}, {path:slot.savedPath},
        {path:'../up.jpg'}, {path:'https://example.test/x.png'}]; notify(live); complete(slot)`);
    await run("openThread({id:'a'},false)");
    assert.equal(run("card().imageSource.url === 'data:image/png;base64,' + png"),true);
    assert.equal(run("rows.get('plot').gallery.children.length"),2);
    assert.equal(run("rows.get('plot').gallery.children[1].imageSource.path"),'/work/source.png');
    assert.match(run("rows.get('plot').gallery.children[1].textContent"),/参考图/);
    assert.equal(run("paths.length || calls.filter(([m]) => m === 'thread/images/read').length"),0);
});

test('returning to a completed background turn fills only its matching path with the received raster', async () => {
    for (const event of ['notify(live); complete()', 'complete(live)', 'notify(live); complete(slot)']) {
        const {run} = await generationPanel();
        run(event);
        assert.equal(run("rows.has('plot')"),false);
        await run("openThread({id:'a'},false)");
        assert.equal(run("readFailed || tasks.has('a')"),false);
        assert.equal(run("card().imageSource.url === 'data:image/png;base64,' + png"),true);
        assert.equal(run("card().showLocal(); card().firstElementChild.src === 'data:image/png;base64,' + png"),true);
        assert.equal(run("paths.length || calls.filter(([m]) => m === 'thread/images/read').length"),0);
    }
});

test('a running generation remembers the first path supplied by history across repeated switches', async () => {
    const {run} = await generationPanel();
    await run(`
        notify({type:'imageGeneration',id:'plot',result:png});
        history.status = 'inProgress';
        openThread({id:'a'},false)
    `);
    assert.equal(run("card().imageSource.url === 'data:image/png;base64,' + png"),true);
    await run("openThread({id:'b'},false)");
    await run("history.items = [{...slot,savedPath:'/other/plot.png'}]; openThread({id:'a'},false)");
    assert.equal(run('readFailed'),false);
    assert.equal(run("card().imageSource.url"),'');
    assert.equal(run('paths.length'),0);
});

test('a cached generation cannot replace a newer image, another slot, a failure or a retraction', async () => {
    for (const change of [
        "history.id = 'other'", "history.items = []", "history.items = [{...slot,id:'different'}]",
        "history.items = [{...slot,savedPath:'/other/plot.png'}]", "history.items = [{...slot,fileId:'two'}]",
        "history.items = [{...slot,imageRef:{...live.imageRef,sourceKey:'different'}}]",
        "history.items = [{...slot,imageRef:{...live.imageRef,index:1}}]",
        "history.items = [{...slot,type:'imageView',path:slot.savedPath}]",
        "history.items = [{...slot,result:'invalid'}]", "history.items = [{...slot,status:'failed'}]",
        "history.items = [{...slot,savedPath:''}]", "history.items = [{...slot,result:'iVBORw0KGgoAAA'}]",
        "complete({...slot,status:'failed'})", "complete({...slot,savedPath:''})",
        "complete({...slot,fileId:'different'})"
    ]) {
        const {run} = await generationPanel();
        run('notify(live); ' + change + '; complete()');
        await run("openThread({id:'a'},false)");
        assert.equal(run('readFailed'),false,change);
        assert.equal(run("card()?.imageSource.url === 'data:image/png;base64,' + png"),false,change);
        if (change.includes('iVBOR')) assert.equal(run('card().imageSource.url'),'data:image/png;base64,iVBORw0KGgoAAA');
        assert.equal(run('paths.length'),0,change);
    }
});

test('generated rasters have one bounded budget across tasks and never retain arbitrary output', async () => {
    const {run} = await generationPanel();
    await run("openThread({id:'c'},false)");
    run(`
        notify(live,'wrong'); notify(live,'turn-a','b');
        notify({id:'cmd',type:'functionCallOutput',output:[{type:'image',data:png}]});
        notify({...slot,result:'https://example.invalid/image.png'});
    `);
    assert.equal(run("tasks.get('a').generated.size + tasks.get('b').generated.size"),0);
    run(`
        for (let i=0;i<5;i++) notify({...slot,id:'g'+i,result:png,extra:'unrelated'});
    `);
    assert.deepEqual(Array.from(run("tasks.get('a').generated.keys()")),['g1','g2','g3','g4']);
    assert.equal(run("JSON.stringify([...tasks.get('a').generated]).includes('unrelated')"),false);
    run(`
        const large = {...slot,result:'iVBORw0KGgo' + 'A'.repeat(4*1024*1024)};
        notify(large);
        notify(large,'turn-b','b');
    `);
    assert.equal(run("tasks.get('a').generated.size"),0);
    assert.equal(run("tasks.get('b').generated.size"),1);
});
