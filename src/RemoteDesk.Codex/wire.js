'use strict';
// codex app-server proxy forwards RFC 6455 bytes over the authenticated SSH channel.
// All three viewers use this reader. Native code accepts only the JSON-RPC methods in protocol.json.
const codexMaxMessage = 8 * 1024 * 1024;
class CodexBytes {
    constructor() { this.data = new Uint8Array(0); this.start = 0; this.end = 0; }
    get length() { return this.end - this.start; }
    get view() { return this.data.subarray(this.start, this.end); }
    consume(count) {
        this.start += count;
        if (this.start === this.end) this.start = this.end = 0;
    }
    append(bytes, limit) {
        const needed = this.length + bytes.length;
        if (needed > limit) throw Error('远端 Codex 消息过大。');
        if (this.end + bytes.length > this.data.length) {
            const size = Math.min(limit, Math.max(4096, needed, this.data.length * 2));
            const next = needed > this.data.length ? new Uint8Array(size) : this.data;
            next.set(this.view); this.end = this.length; this.start = 0; this.data = next;
        }
        this.data.set(bytes, this.end); this.end += bytes.length;
    }
}
class CodexWire {
    constructor(accept, ready, message, pong, close, oversizedReply) {
        this.accept = accept; this.ready = ready; this.message = message; this.pong = pong; this.close = close;
        this.oversizedReply = oversizedReply;
        this.input = new CodexBytes(); this.fragment = null; this.open = false; this.closed = false;
        this.utf8 = new TextDecoder('utf-8', {fatal:true});
    }
    push(encoded) {
        if (this.closed) return;
        const bytes = Uint8Array.from(atob(encoded), c => c.charCodeAt(0));
        this.input.append(bytes, codexMaxMessage + 65536);
        if (!this.open && !this.upgrade()) return;
        if (this.stdio) this.lines();
        else while (!this.closed && this.frame()) { /* consume every complete frame in this SSH read */ }
    }
    upgrade() {
        const data = this.input.view;
        const marker = 'RD-CODEX-STDIO/1\r\n';
        if (data[0] === 82) {
            if (data.length < marker.length) return false;
            const value = this.utf8.decode(data.subarray(0,marker.length));
            if (value !== marker && value !== 'RD-CODEX-STDIO/2\r\n') throw Error('远端 Codex 启动响应无效。');
            this.input.consume(marker.length); this.open = this.stdio = true; this.scanned = 0;
            this.ready(true, value !== marker); return true;
        }
        let end = 0;
        while (end + 3 < data.length && end < 8192 &&
            !(data[end] === 13 && data[end+1] === 10 && data[end+2] === 13 && data[end+3] === 10)) end++;
        if (end >= 8192) throw Error('远端后台服务的握手无效。');
        if (end + 3 >= data.length) return false;
        const header = this.utf8.decode(data.subarray(0, end));
        const lines = header.split('\r\n'), fields = new Map();
        if (!/^HTTP\/1\.1 101(?: |$)/.test(lines.shift())) throw Error('远端未接受 Codex 后台连接。');
        for (const line of lines) {
            const sep = line.indexOf(':');
            if (sep < 1) throw Error('远端 Codex 握手字段无效。');
            fields.set(line.slice(0, sep).toLowerCase(), line.slice(sep + 1).trim());
        }
        if (fields.get('sec-websocket-accept') !== this.accept || fields.get('upgrade')?.toLowerCase() !== 'websocket' ||
            !fields.get('connection')?.toLowerCase().split(/\s*,\s*/).includes('upgrade'))
            throw Error('远端 Codex 后台连接校验失败。');
        this.input.consume(end + 4); this.open = true; this.ready(false); return true;
    }
    // Only discard a reply we can positively match to a pending read. Never
    // swallow unknown/oversized commands, approval requests or turn events.
    discardReply(bytes) {
        if (!this.oversizedReply) return false;
        const header = new TextDecoder().decode(bytes.subarray(0,256));
        const match = /^\s*\{\s*"id"\s*:\s*(\d+)\s*,\s*"result"\s*:/.exec(header);
        return match && this.oversizedReply(Number(match[1]));
    }
    lines() {
        for (;;) {
            const data = this.input.view, end = data.indexOf(10, this.scanned);
            const length = end < 0 ? data.length : end;
            if (this.skippingLine || length > codexMaxMessage) {
                if (!this.skippingLine && !this.discardReply(data)) throw Error('远端 Codex 消息过大。');
                this.skippingLine = end < 0 ? (this.skippingLine || 0) + length : 0;
                if (this.skippingLine > 64 * 1024 * 1024) throw Error('远端 Codex 消息过大。');
                this.input.consume(end < 0 ? length : length + 1);
                this.scanned = 0;
                if (end < 0) return;
                continue;
            }
            if (end < 0) { this.scanned = data.length; return; }
            const msg = JSON.parse(this.utf8.decode(data.subarray(0,end)));
            this.input.consume(end + 1); this.scanned = 0; this.message(msg);
        }
    }
    frame() {
        const b = this.input.view;
        if (this.skipBytes) {
            const n = Math.min(b.length,this.skipBytes);
            this.skipBytes -= n;
            this.input.consume(n);
            return this.skipBytes === 0;
        }
        if (b.length < 2) return false;
        const final = Boolean(b[0] & 128), op = b[0] & 15;
        if ((b[0] & 112) || (b[1] & 128)) throw Error('远端返回了无效的 WebSocket 帧。');
        let size = b[1], offset = 2;
        if (size === 126) {
            if (b.length < 4) return false;
            size = b[2] * 256 + b[3]; offset = 4;
            if (size < 126) throw Error('远端消息长度无效。');
        } else if (size === 127) {
            if (b.length < 10) return false;
            const n = new DataView(b.buffer, b.byteOffset, 10);
            if (n.getUint32(2) !== 0) throw Error('远端 Codex 消息过大。');
            size = n.getUint32(6); offset = 10;
            if (size <= 65535) throw Error('远端消息长度无效。');
        }
        if (size > codexMaxMessage && final && op === 1 && !this.fragment && this.oversizedReply && size <= 64 * 1024 * 1024) {
            if (b.length < offset + 256) return false;
            if (this.discardReply(b.subarray(offset))) {
                this.input.consume(offset);
                this.skipBytes = size;
                return true;
            }
        }
        if (size > codexMaxMessage || (op >= 8 && (!final || size > 125))) throw Error('远端消息长度无效。');
        if (b.length < size + offset) return false;
        const data = b.subarray(offset, offset + size);
        if (op === 8) { this.closed = true; this.close(); }
        else if (op === 9) this.pong(btoa(String.fromCharCode(...data)));
        else if (op !== 10) {
            if (op !== (this.fragment ? 0 : 1)) throw Error('远端 Codex 消息分片无效。');
            if (!final && !this.fragment) this.fragment = new CodexBytes();
            if (this.fragment) this.fragment.append(data, codexMaxMessage);
            if (final) {
                const msg = JSON.parse(this.utf8.decode(this.fragment ? this.fragment.view : data));
                this.fragment = null;
                if (!msg || typeof msg !== 'object' || Array.isArray(msg)) throw Error('远端 Codex 消息无效。');
                this.message(msg);
            }
        }
        this.input.consume(size + offset); return true;
    }
}
