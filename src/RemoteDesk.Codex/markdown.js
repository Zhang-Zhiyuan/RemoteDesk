'use strict';

// Use the offline parser for tokenization only. Never insert HTML, attributes
// or arbitrary element names supplied by a conversation into the WebView.
let conversationParser;
let parserRetried = false;
// The Android origin serves only bundled assets. If the initial script
// failed, retry that same resource once, keeping messages readable meanwhile.
function retryBundledParser() {
    if (parserRetried || !window.RemoteCodex || !document.head) return;
    parserRetried = true;
    const script = document.createElement('script');
    script.src = 'markdown-it.min.js';
    script.onload = () => {
        script.remove();
        if (typeof markdownit !== 'function') return;
        for (const body of document.querySelectorAll('.markdown')) {
            if (body.mdWaiting) renderMarkdown(body,body.mdSource,body.mdImageRoot);
        }
    };
    script.onerror = () => script.remove();
    document.head.append(script);
}
// CommonMark treats punctuation beside a word as the wrong side of an
// emphasis delimiter. Chinese messages often omit the space in “**注意：**请”.
// Adapt this parser's delimiter scan only. Rewriting the source would also
// change literal code, escaped stars, link destinations and copied text.
const mdCjkWord = /[A-Za-z0-9\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af\uf900-\ufaff]/;
// A Windows separator before punctuation (notably "\.codex" and "\_")
// is normally consumed as a Markdown escape. Work only on the destination,
// leaving prose, literal code and ordinary web links to the standard parser.
function pictureDestination(parse, src, start, end, cwd) {
    const original = parse(src,start,end);
    if (!requestImagePreview || start >= end || /^<?(?:data:|https?:|\/\/)/i.test(src.slice(start,start+9))) return original;
    const local = src.slice(start,Math.min(end,start+4098));
    const angled = local[0] === '<';
    const path = angled ? local.slice(1) : local;
    const windows = /^(?:file:\/\/)?\/?[a-z]:\\/i.test(path) ||
        (/^\/?[a-z]:[\\/]/i.test(cwd) && /^[^:\/\\<>\r\n)]+\\/.test(path));
    // Preserve already escaped separators and parentheses in the filename.
    const candidate = windows ? local.replace(/\\\\|\\[()]|\\/g,seq => seq.length === 2 ? seq : '/') : local;
    if (candidate !== local) {
        const fixed = parse(candidate,0,candidate.length);
        // If the preserved separators expose "..", let imagePath reject it.
        // Falling back to the escaped name can point at a different file.
        if (fixed.ok && /\.(?:png|jpe?g|gif|webp)$/i.test(fixed.str)) return {...fixed,pos:fixed.pos+start};
    }
    // Some replies leave spaces in unquoted image destinations. Only extend
    // an inline link up to its matching ')' on this line, never into a title.
    if (angled || !original.ok || src[original.pos] !== ' ' || !/\]\(\s*$/.test(src.slice(Math.max(0,start-12),start)) ||
        imagePath(original.str,true,cwd)) return original;
    let depth = 0;
    for (let i=0; i<candidate.length; ++i) {
        const ch = candidate[i];
        if (ch === '\n' || ch === '\r' || ch === '<' || ch === '>' || ch === '"' || ch === '[' || ch === ']') break;
        if (ch === '\\' && /[()\\]/.test(candidate[i+1])) { ++i; continue; }
        if (ch === '(' && ++depth > 32) break;
        if (ch === ')' && depth-- === 0) {
            const str = candidate.slice(0,i).trimEnd().replace(/\\([()\\])/g,'$1');
            if (imagePath(str,true,cwd)) return {ok:true,pos:start+i,str};
            break;
        }
    }
    return original;
}
function parseConversation(text, env, cwd) {
    if (!conversationParser) {
        conversationParser = markdownit({html:false, breaks:true, linkify:true, maxNesting:20});
        // A repository filename such as README.md is not a web address.
        conversationParser.linkify.set({fuzzyLink:false, fuzzyEmail:false});
        const normalize = conversationParser.normalizeLink;
        conversationParser.normalizeLink = uri => /^data:image\//i.test(uri) ? uri : normalize(uri);
        const valid = conversationParser.validateLink;
        conversationParser.validateLink = uri => valid(uri) ||
            Boolean(requestImagePreview && /^file:\/\/\//i.test(uri) && imagePath(uri,true));
        const inline = conversationParser.inline;
        inline.State = class extends inline.State {
            scanDelims(start, splitWord) {
                const run = super.scanDelims(start, splitWord);
                if (run.length === 2 && this.src[start] === '*') {
                    const before = this.src[start - 1] || '', after = this.src[start + 2] || '';
                    if (/[「『《〈【（〔“‘]/.test(after) && mdCjkWord.test(before)) run.can_open = true;
                    if (/[」』》〉】）〕”’：；！？。，、…]/.test(before) && mdCjkWord.test(after)) run.can_close = true;
                }
                return run;
            }
        };
    }
    const helpers = conversationParser.helpers;
    const parse = helpers.parseLinkDestination;
    helpers.parseLinkDestination = (src,start,end) => pictureDestination(parse,src,start,end,cwd);
    try { return conversationParser.parse(text, env); }
    finally { helpers.parseLinkDestination = parse; }
}

function mdElement(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
}

async function copyPanelText(text) {
    try { await navigator.clipboard.writeText(text); return true; }
    catch { /* Some WebViews only offer the selection-based API. */ }
    const previous = document.activeElement;
    const input = mdElement('textarea','sr');
    input.value = text;
    input.readOnly = true;
    document.body.append(input);
    try {
        input.focus({preventScroll:true});
        input.select();
        return document.execCommand('copy');
    } catch { return false; }
    finally { input.remove(); previous?.focus({preventScroll:true}); }
}

function copyControl(label, source) {
    const button = mdElement('button','copyText',label);
    button.type = 'button';
    button.setAttribute('aria-live','polite');
    let reset;
    button.onclick = async () => {
        const ok = await copyPanelText(source());
        button.textContent = ok ? '已复制' : '请手动复制';
        clearTimeout(reset);
        reset = setTimeout(() => { button.textContent = label; }, 1800);
    };
    return button;
}

// Code is selectable and copyable immediately. Coloring is optional and can
// never delay the first paint or replace the source used for copying.
const codeQueue = new Set();
let codeWorker, codeBusy = false, codeDisabled = false, codeObserver;
function highlightNext() {
    if (codeBusy || codeDisabled || !codeQueue.size) return;
    let code;
    for (const entry of codeQueue) {
        codeQueue.delete(entry);
        if (entry.isConnected) { code = entry; break; }
    }
    if (!code) return;
    const source = code.mdSource;
    try {
        if (!codeWorker) codeWorker = new Worker('syntax-worker.js');
    } catch { codeDisabled = true; codeQueue.clear(); return; }
    codeBusy = true;
    const worker = codeWorker;
    const finish = () => {
        clearTimeout(timer);
        worker.onmessage = worker.onerror = null;
        codeBusy = false;
        highlightNext();
    };
    const timer = setTimeout(() => {
        worker.terminate();
        codeWorker = null;
        finish();
    }, 1800);
    worker.onerror = () => {
        worker.terminate();
        codeDisabled = true;
        codeQueue.clear();
        finish();
    };
    worker.onmessage = ({data}) => {
        try {
            // A stream may have appended more code while the worker was busy.
            if (!code.isConnected || code.mdSource !== source || !data.length ||
                data.map(p => p[1]).join('') !== source) return;
            if (window.getSelection()?.containsNode(code,true)) return;
            const fragment = document.createDocumentFragment();
            for (const [color, value] of data) fragment.append(color ? mdElement('span','syntax-' + color,value) : value);
            code.replaceChildren(fragment);
        } finally { finish(); }
    };
    try { worker.postMessage({language:code.dataset.language,source}); }
    catch { worker.onerror(); }
}

function cancelHighlight(code) {
    codeObserver?.unobserve(code);
    codeQueue.delete(code);
    clearTimeout(code.colorTimer);
    code.colorTimer = 0;
}

function observeCode(code, lang, defer = false) {
    if (codeDisabled || typeof Worker === 'undefined' || typeof IntersectionObserver === 'undefined' || !lang) return;
    if (defer) cancelHighlight(code);
    if (!code.mdSource || code.mdSource.length > 32768) return;
    code.dataset.language = lang.toLowerCase();
    // Don't tokenize and repaint thousands of spans for every streamed chunk.
    if (defer) {
        code.colorTimer = setTimeout(() => {
            code.colorTimer = 0;
            if (code.isConnected) observeCode(code, lang);
        }, 250);
        return;
    }
    try {
        if (!codeObserver) codeObserver = new IntersectionObserver(entries => {
            for (const entry of entries) if (entry.isIntersecting && !entry.target.colorTimer && entry.target.mdSource.length <= 32768) {
                codeObserver.unobserve(entry.target);
                codeQueue.add(entry.target);
            }
            highlightNext();
        }, {root:el('transcript'), rootMargin:'160px'});
        codeObserver.observe(code);
    } catch {
        // Some embedded browsers expose an incomplete observer. Losing
        // syntax colors must not turn the entire answer into plain text.
        codeDisabled = true;
        codeObserver = null;
        codeQueue.clear();
    }
}

function updateCode(frame, source, delta) {
    const code = frame.codeNode;
    const previous = code.mdSource;
    if (previous === source) return;
    // Keep the scroller, selection, copy button and previously highlighted spans
    // in place. A closing fence can also remove a partial delimiter.
    if (delta !== undefined || source.startsWith(previous)) {
        if (delta === undefined) delta = source.slice(previous.length);
        if (code.lastChild?.nodeType === 3) code.lastChild.appendData(delta);
        else code.append(delta);
    } else code.textContent = source;
    code.mdSource = source;
    observeCode(code, frame.language, true);
}

function codeFrame(token) {
    const lang = (token.info || '').trim().split(/\s+/,1)[0];
    const frame = mdElement('div','codeFrame');
    const bar = mdElement('div','codeBar');
    const pre = mdElement('pre');
    const code = mdElement('code','',token.content);
    const title = /^[a-z0-9+#._-]{1,30}$/i.test(lang) ? lang : '代码';
    frame.codeNode = code;
    frame.language = title === '代码' ? '' : lang;
    frame.info = token.info;
    code.mdSource = token.content;
    bar.append(mdElement('span','',title), copyControl('复制代码', () => code.mdSource));
    pre.tabIndex = 0;
    pre.append(code);
    frame.append(bar, pre);
    observeCode(code,frame.language);
    return frame;
}

function webAddress(value) {
    if (!/^https?:\/\//i.test(value) || value.length > 8192) return '';
    try {
        const url = new URL(value);
        if (!url.username && !url.password && ['http:','https:'].includes(url.protocol)) return url.href;
    } catch { /* Display the label only. */ }
    return '';
}

function mdLink(raw, cwd) {
    const href = webAddress(raw);
    if (!href) {
        const preview = pathButton(imagePath(raw,true,cwd));
        if (preview) {
            preview.textContent = '查看远端图片 · ';
            return preview;
        }
        const label = mdElement('span','localRef');
        if (raw && !/^data:/i.test(raw)) label.title = raw.slice(0,1024);
        return label;
    }
    const link = mdElement('a');
    link.href = href;
    link.title = href;
    link.target = '_blank';
    link.rel = 'noopener noreferrer';
    if (window.RemoteCodex) {
        // The Android WebView must not navigate away from its private origin.
        link.title = '点击复制链接';
        link.onclick = async e => {
            e.preventDefault();
            const ok = await copyPanelText(href);
            const feedback = mdElement('span','linkFeedback',ok ? '链接已复制' : href);
            link.after(feedback);
            setTimeout(() => feedback.remove(), ok ? 1800 : 8000);
        };
    }
    return link;
}

function inlinePicture(token, inLink, cwd) {
    const src = token.attrGet('src') || '', alt = token.content || '图片';
    const url = rasterUrl(src);
    if (!inLink && !url) {
        const preview = pathButton(imagePath(src,true,cwd));
        if (preview) return preview;
    }
    if (!url || inLink) return mdElement('span','imageAlt',alt);
    const container = mdElement('span','gallery inlinePicture');
    container.append(imageCard({url,label:alt},0));
    return container;
}

const mdTags = new Set(['p','h1','h2','h3','h4','h5','h6','blockquote','ol','ul','li','em','strong','s',
    'table','thead','tbody','tr','th','td']);
function appendMarkdown(container, tokens, task = false, cwd) {
    const stack = [container];
    let inLink = false;
    for (const token of tokens) {
        const parent = stack[stack.length-1];
        if (token.nesting < 0) {
            if (token.type === 'link_close') inLink = false;
            stack.pop();
        } else if (token.nesting > 0) {
            const tag = token.tag;
            let node;
            if (token.type === 'link_open') {
                node = mdLink(token.attrGet('href') || '',cwd);
                inLink = true;
            } else {
                if (!mdTags.has(tag)) throw Error('Unsupported Markdown element');
                node = mdElement(tag);
            }
            if (tag === 'ol' && token.attrGet('start')) node.start = Number(token.attrGet('start'));
            if (tag === 'th' || tag === 'td') {
                const align = /^text-align:(right|center)$/.exec(token.attrGet('style'));
                if (align) node.className = 'align-' + align[1];
                if (tag === 'th') node.scope = 'col';
            }
            if (tag === 'table') {
                const scroller = mdElement('div','tableScroll');
                scroller.tabIndex = 0;
                scroller.append(node);
                parent.append(scroller);
            } else parent.append(node);
            stack.push(node);
        } else if (token.type === 'inline') {
            const listItem = stack[stack.length-2];
            appendMarkdown(parent,token.children,listItem?.tagName === 'LI' && listItem.firstElementChild === parent,cwd);
        } else if (token.type === 'fence' || token.type === 'code_block') parent.append(codeFrame(token));
        else if (token.type === 'code_inline') parent.append(mdElement('code','',token.content));
        else if (token.type === 'softbreak' || token.type === 'hardbreak') parent.append(mdElement('br'));
        else if (token.type === 'hr') parent.append(mdElement('hr'));
        else if (token.type === 'image') parent.append(inlinePicture(token,inLink,cwd));
        else if (token.content) {
            const check = task && token === tokens[0] && /^\[([ xX])\](?:\s+|$)/.exec(token.content);
            if (check) {
                const box = mdElement('input');
                box.type = 'checkbox';
                box.disabled = true;
                box.checked = check[1] !== ' ';
                parent.parentElement.className = 'task';
                parent.append(box,token.content.slice(check[0].length));
            } else parent.append(token.content);
        }
    }
}

const markdownLimit = 262144;
const largeFenceLimit = 1048576;
const simpleFence = /^(?:```|~~~)[a-z0-9+#._-]{0,30}[ \t]*\r?\n/i;
function boundedMarkdown(text) {
    if (text.length <= markdownLimit) return true;
    // A leading code fence is one text node. Keep the normal DOM limit for
    // anything that could follow its first possible closing delimiter.
    if (text.length <= largeFenceLimit && simpleFence.test(text)) {
        const end = text.search(text[0] === '~' ? /[\r\n] {0,3}~{3,}[ \t]*(?:[\r\n]|$)/ :
            /[\r\n] {0,3}`{3,}[ \t]*(?:[\r\n]|$)/);
        if (end < 0 || text.length - end <= markdownLimit) return true;
    }
    return text.replace(/data:image\/[a-z]+;base64,[a-z0-9+/=]+/gi,'').length <= markdownLimit;
}

function renderMarkdown(body, text, cwd = '') {
    const root = requestImagePreview ? drivePath(cwd) : '';
    if (body.mdImageRoot !== root) {
        body.mdImageRoot = root;
        body.mdOpenFence = body.mdBlocks = null;
    } else if (body.mdSource === text && !(body.mdWaiting && typeof markdownit === 'function')) return;
    body.mdWaiting = false;
    try {
        // Only a plain, unindented, unclosed top-level fence can take this
        // path. Let the parser handle possible closing marks and normalization.
        const open = body.mdOpenFence;
        if (open && text.length <= open.limit && text.startsWith(body.mdSource)) {
            const delta = text.slice(body.mdSource.length);
            if (!delta.includes(open.mark) && !/[\r\0]|[ \t]$/.test(delta)) {
                updateCode(open.frame, open.frame.codeNode.mdSource + delta, delta);
                body.mdSource = text;
                return;
            }
        }
        body.mdOpenFence = null;
        // Keep exceptionally large logs readable without building a huge DOM.
        if (!boundedMarkdown(text)) throw Error('Large plain text');
        if (typeof markdownit !== 'function') {
            body.mdWaiting = true;
            retryBundledParser();
            throw Error('Parser unavailable');
        }
        const env = {};
        const tokens = parseConversation(text, env,root);
        const lines = text.split(/\r\n?|\n/);
        const blocks = [], fragment = document.createDocumentFragment();
        const previous = body.mdBlocks || [];
        let common = 0;
        for (let i = 0; i < tokens.length;) {
            const token = tokens[i];
            if (token.type === 'fence' || token.type === 'code_block') {
                let frame = common === blocks.length && previous[common];
                if (frame?.codeNode && frame.info === token.info) {
                    updateCode(frame, token.content);
                    common++;
                } else {
                    frame = codeFrame(token);
                    fragment.append(frame);
                }
                blocks.push(frame);
                if (token.type === 'fence' && i === tokens.length - 1 && token.map &&
                    token.map[0] + 1 < lines.length && lines[token.map[0]].startsWith(token.markup) &&
                    !text.endsWith('\r') && lines.slice(token.map[0] + 1).join('\n') === token.content) {
                    const limit = i === 0 && simpleFence.test(text) ? largeFenceLimit : markdownLimit;
                    body.mdOpenFence = {frame, mark:token.markup[0], limit};
                }
                i++;
                continue;
            }
            let end = i + 1;
            while (end < tokens.length && tokens[end].level > 0) end++;
            if (token.nesting === 1) end++;
            // Reuse unchanged leading blocks while streaming. Reference-style
            // links can change earlier paragraphs, so always re-render those.
            const key = token.map && !env.references ? token.type + '\n' + lines.slice(...token.map).join('\n') : null;
            if (key && common === blocks.length && previous[common] === key) common++;
            else appendMarkdown(fragment, tokens.slice(i,end),false,root);
            blocks.push(key);
            i = end;
        }
        while (body.childNodes.length > common) {
            if (codeObserver) for (const code of body.lastChild.querySelectorAll('code[data-language]')) cancelHighlight(code);
            body.lastChild.remove();
        }
        body.append(fragment);
        body.mdBlocks = blocks;
    } catch {
        // A single malformed item must never terminate the SSH event loop.
        if (codeObserver) for (const code of body.querySelectorAll('code[data-language]')) cancelHighlight(code);
        body.replaceChildren(mdElement('div','plainText',text));
        body.mdBlocks = null;
        body.mdOpenFence = null;
    }
    body.mdSource = text;
}
