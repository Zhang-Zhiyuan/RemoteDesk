'use strict';

// Use the offline parser for tokenization only. Never insert HTML, attributes
// or arbitrary element names supplied by a conversation into the WebView.
let conversationParser;
function parseConversation(text, env) {
    if (!conversationParser) {
        conversationParser = markdownit({html:false, breaks:true, linkify:true, maxNesting:20});
        // A repository filename such as README.md is not a web address.
        conversationParser.linkify.set({fuzzyLink:false, fuzzyEmail:false});
        const normalize = conversationParser.normalizeLink;
        conversationParser.normalizeLink = uri => /^data:image\//i.test(uri) ? uri : normalize(uri);
    }
    return conversationParser.parse(text, env);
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
    const source = code.textContent;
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
            if (!code.isConnected || !data.length || data.map(p => p[1]).join('') !== source) return;
            if (window.getSelection()?.containsNode(code,true)) return;
            const fragment = document.createDocumentFragment();
            for (const [color, value] of data) fragment.append(color ? mdElement('span','syntax-' + color,value) : value);
            code.replaceChildren(fragment);
        } finally { finish(); }
    };
    worker.postMessage({language:code.dataset.language,source});
}

function observeCode(code, lang) {
    if (codeDisabled || typeof Worker === 'undefined' || typeof IntersectionObserver === 'undefined' ||
        !lang || !code.textContent || code.textContent.length > 32768) return;
    code.dataset.language = lang.toLowerCase();
    codeObserver ??= new IntersectionObserver(entries => {
        for (const entry of entries) if (entry.isIntersecting) {
            codeObserver.unobserve(entry.target);
            codeQueue.add(entry.target);
        }
        highlightNext();
    }, {root:el('transcript'), rootMargin:'160px'});
    codeObserver.observe(code);
}

function codeFrame(token) {
    const lang = (token.info || '').trim().split(/\s+/,1)[0];
    const frame = mdElement('div','codeFrame');
    const bar = mdElement('div','codeBar');
    const pre = mdElement('pre');
    const code = mdElement('code','',token.content);
    const title = /^[a-z0-9+#._-]{1,30}$/i.test(lang) ? lang : '代码';
    bar.append(mdElement('span','',title), copyControl('复制代码', () => code.textContent));
    pre.tabIndex = 0;
    pre.append(code);
    frame.append(bar, pre);
    if (title !== '代码') observeCode(code,lang);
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

function mdLink(raw) {
    const href = webAddress(raw);
    if (!href) {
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

function inlinePicture(token, inLink) {
    const src = token.attrGet('src') || '', alt = token.content || '图片';
    const url = rasterUrl(src);
    if (!url || inLink) return mdElement('span','imageAlt',alt);
    const container = mdElement('span','gallery inlinePicture');
    container.append(imageCard({url,label:alt},0));
    return container;
}

const mdTags = new Set(['p','h1','h2','h3','h4','h5','h6','blockquote','ol','ul','li','em','strong','s',
    'table','thead','tbody','tr','th','td']);
function appendMarkdown(container, tokens, task = false) {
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
                node = mdLink(token.attrGet('href') || '');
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
            appendMarkdown(parent,token.children,listItem?.tagName === 'LI' && listItem.firstElementChild === parent);
        } else if (token.type === 'fence' || token.type === 'code_block') parent.append(codeFrame(token));
        else if (token.type === 'code_inline') parent.append(mdElement('code','',token.content));
        else if (token.type === 'softbreak' || token.type === 'hardbreak') parent.append(mdElement('br'));
        else if (token.type === 'hr') parent.append(mdElement('hr'));
        else if (token.type === 'image') parent.append(inlinePicture(token,inLink));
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

function renderMarkdown(body, text) {
    if (body.mdSource === text) return;
    try {
        // Keep exceptionally large logs readable without building a huge DOM.
        if (text.length > 262144 && text.replace(/data:image\/[a-z]+;base64,[a-z0-9+/=]+/gi,'').length > 262144)
            throw Error('Large plain text');
        const env = {};
        const tokens = parseConversation(text, env);
        const lines = text.split(/\r\n?|\n/);
        const blocks = [], fragment = document.createDocumentFragment();
        const previous = body.mdBlocks || [];
        let common = 0;
        for (let i = 0; i < tokens.length;) {
            const token = tokens[i];
            let end = i + 1;
            while (end < tokens.length && tokens[end].level > 0) end++;
            if (token.nesting === 1) end++;
            // Reuse unchanged leading blocks while streaming. Reference-style
            // links can change earlier paragraphs, so always re-render those.
            const key = token.map && !env.references ? token.type + '\n' + lines.slice(...token.map).join('\n') : null;
            if (key && common === blocks.length && previous[common] === key) common++;
            else appendMarkdown(fragment, tokens.slice(i,end));
            blocks.push(key);
            i = end;
        }
        while (body.childNodes.length > common) {
            if (codeObserver) for (const code of body.lastChild.querySelectorAll('code[data-language]'))
                codeObserver.unobserve(code);
            body.lastChild.remove();
        }
        body.append(fragment);
        body.mdBlocks = blocks;
    } catch {
        // A single malformed item must never terminate the SSH event loop.
        body.replaceChildren(mdElement('div','plainText',text));
        body.mdBlocks = null;
    }
    body.mdSource = text;
}
