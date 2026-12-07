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
        if (!elements.has(id)) elements.set(id,{value:'',children:[],contains(){return false;},setAttribute(){},replaceChildren(){}});
        return elements.get(id);
    };
    const media = {matches:narrow, addEventListener(event, listener){this.change = listener;}};
    const ctx = vm.createContext({document:{getElementById:element,addEventListener(){}},matchMedia:()=>media,
        window:{RemoteCodex:{ready(){},close(){},send(raw){sent.push(JSON.parse(raw));return true;}}},
        cancelAnimationFrame(){},clearTimeout,setTimeout,Option:class {}});
    const app = fs.readFileSync(path.join(__dirname,'../src/RemoteDesk.Codex/app.js'),'utf8');
    vm.runInContext(app,ctx);
    return {ctx, sent, element, media};
}

test('Android Back consumes only the mobile history overlay and preserves the draft', () => {
    const {ctx, sent, element, media} = loadPanel(true);
    element('prompt').value = 'draft';
    assert.equal(element('chat').inert, true);
    assert.equal(ctx.window.codexBack(), true);
    assert.equal(element('historyBackdrop').hidden, true);
    assert.equal(element('chat').inert, false);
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
