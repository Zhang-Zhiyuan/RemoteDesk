'use strict';

// Do not use file paths or network URLs as image sources. Path-only images
// require a separate confirmed read through the panel's SSH connection.
function rasterUrl(value) {
    if (typeof value !== 'string' || value.length > 8 * 1024 * 1024) return '';
    const payload = value.replace(/^data:image\/(?:png|jpe?g|gif|webp);base64,/i, '');
    if (!/^[a-z0-9+/]+={0,2}$/i.test(payload)) return '';
    let mime;
    if (payload.startsWith('iVBORw0KGgo')) mime = 'png';
    else if (payload.startsWith('/9j/')) mime = 'jpeg';
    else if (/^R0lGOD[ld]h/.test(payload)) mime = 'gif';
    else if (/^UklGR[A-Za-z0-9+/]{11}/.test(payload) && atob(payload.slice(0,16)).slice(8) === 'WEBP') mime = 'webp';
    return mime ? 'data:image/' + mime + ';base64,' + payload : '';
}

let requestImagePreview;
// Some Windows app-server builds report a verbatim drive path. SFTP needs
// the ordinary drive form. Never strip UNC shares or other device prefixes.
function drivePath(value) {
    return typeof value === 'string' ? value.replace(/^\\\\\?\\(?=[a-z]:\\)/i,'') : value;
}
function imagePath(value, encoded = false, cwd = '') {
    if (typeof value !== 'string' || !value || value.length > 4096) return '';
    if (!encoded) value = drivePath(value);
    if (/^file:\/\/\/(?!\/)/i.test(value)) {
        value = value.slice(7);
        encoded = true;
    }
    if (encoded) {
        if (/[?#]|^%(?:2f|5c)/i.test(value)) return '';
        try { value = decodeURIComponent(value); } catch { return ''; }
    }
    // A relative link is meaningful only in the project that produced it.
    // Never use the page origin, a local directory or a different thread.
    if (!/^(?:\/|[a-z]:[\\/])/i.test(value)) {
        cwd = drivePath(cwd);
        if (typeof cwd !== 'string' || !cwd || cwd.length > 2048 || /^[\\~]|:/.test(value)) return '';
        if (/^\/?[a-z]:[\\/]/i.test(cwd)) {
            cwd = cwd.replace(/\\/g,'/');
            value = value.replace(/\\/g,'/');
        } else if (!cwd.startsWith('/') || cwd.includes(':')) return '';
        value = value.replace(/^\.\//,'');
        if (!value || value.startsWith('/')) return '';
        value = cwd.replace(/\/$/,'') + '/' + value;
    }
    if (/^\/?[a-z]:[\\/]/i.test(value)) value = value.replace(/\\/g,'/');
    if (value.length > 2048 || !/^(?:\/?[a-z]:)?\/[^:]+\.(?:png|jpe?g|gif|webp)$/i.test(value) ||
        /[\\*?%#\[\]\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]|\/\/|\/\.{1,2}\//.test(value)) return '';
    return value;
}
// Codex may use a drive path for a live item and a file URI in history.
// Compare only the drive prefix case-insensitively, never the rest of a name.
function imageFileKey(path) {
    return typeof path === 'string' ? path.replace(/^\/?([a-z]):\//i, (_,drive) => '/' + drive.toUpperCase() + ':/') : path;
}
function pathButton(path, existing) {
    if (!path || !requestImagePreview) return null;
    const button = existing || document.createElement('button');
    button.disabled = closed || imageOffline;
    button.type = 'button';
    button.className = 'pathPreview';
    button.textContent = '查看远端图片 · ' + path.split('/').pop();
    button.onclick = event => {
        if (event.isTrusted && button.isConnected && !closed && !imageOffline) requestImagePreview(path);
    };
    return button;
}

// On desktop the browser talks only to its own authenticated loopback panel.
// Keep confirmation and cancellation separate from the Codex RPC read queue.
let pendingFile, previewObjectUrl;
function revokePendingUrl(request) {
    if (request.url) URL.revokeObjectURL(request.url);
    request.url = null;
}
function cancelFilePreview() {
    if (!pendingFile) return false;
    pendingFile.controller?.abort();
    revokePendingUrl(pendingFile);
    pendingFile = null;
    el('filePreview').close();
    el('fileRead').onclick = null;
    for (const id of ['fileDevice','filePath','fileStatus']) el(id).textContent = '';
    return true;
}
function confirmFilePreview(path, read) {
    if (pendingFile || imageOffline || closed || !imagePath(path) || el('preview').open) return;
    path = imageFileKey(path);
    const dialog = el('filePreview'), button = el('fileRead'), note = el('fileStatus');
    const request = pendingFile = {};
    el('fileDevice').textContent = el('hostName').textContent;
    el('filePath').textContent = path;
    el('fileCancel').onclick = cancelFilePreview;
    dialog.oncancel = event => { event.preventDefault(); cancelFilePreview(); };
    note.hidden = true;
    button.disabled = false;
    button.onclick = async event => {
        if (!event.isTrusted || button.disabled || request !== pendingFile || !dialog.open || imageOffline || closed) return;
        button.disabled = true;
        const controller = request.controller = new AbortController();
        note.hidden = false;
        note.textContent = '正在读取图片…';
        try {
            const blob = await read(path,controller);
            if (request !== pendingFile) return;
            if (blob.size > 8 * 1024 * 1024 || !/^image\/(?:png|jpeg|webp|gif)$/.test(blob.type))
                throw Error('远端没有返回支持的图片。');
            const header = await uploadData(blob,true);
            const bytes = new DataView(header);
            const size = blob.type === 'image/gif' && bytes.byteLength >= 10 ?
                [bytes.getUint16(6,true),bytes.getUint16(8,true)] : uploadDimensions(header);
            if (!size || !size[0] || !size[1]) throw Error('无法识别图片尺寸。');
            if (size[0] * size[1] > 64 * 1024 * 1024 || Math.max(...size) > 32768)
                throw Error('图片分辨率过大，无法安全预览。');
            if (request !== pendingFile) return;
            const img = new Image();
            img.alt = path.split('/').pop();
            // Keep the bounded response in binary form. Only local object
            // URLs created here are allowed, never a URL from the transcript.
            img.src = request.url = URL.createObjectURL(blob);
            await img.decode();
            if (request !== pendingFile) return;
            previewObjectUrl = request.url;
            request.url = null;
            cancelFilePreview();
            previewImage(img);
        } catch (error) {
            revokePendingUrl(request);
            if (request !== pendingFile) return;
            button.disabled = false;
            note.textContent = controller.signal.aborted ? '读取超时。可点击“读取并预览”重试。' :
                (error instanceof Error && error.name === 'Error' ? error.message : '无法预览这张图片，请检查连接和文件内容。');
        }
    };
    dialog.showModal();
    el('filePath').scrollTop = 0;
}

function itemContent(item, threadId, turnId, cwd) {
    const images = [];
    let text = '';
    function add(part, index, value, label, path) {
        const ref = part.imageRef;
        let params;
        if (threadId && turnId && item.id && ref && ref.turnId === turnId && ref.itemId === item.id && ref.index === index &&
            (ref.sourceKey == null || (typeof ref.sourceKey === 'string' && ref.sourceKey.length <= 1024))) {
            params = {threadId, turnId, itemId:item.id, index};
            if (ref.sourceKey != null) params.sourceKey = ref.sourceKey;
        }
        const url = rasterUrl(value);
        const fileValue = !url && imagePath(value,false,cwd);
        if (path) path = imagePath(path,false,cwd) || path;
        else if (fileValue) path = fileValue;
        const file = typeof path === 'string' ? path.split(/[\\/]/).pop() : '';
        const attachment = threadId && turnId && item.id && (!ref || params) && (!value || url || fileValue) ?
            JSON.stringify([threadId, turnId, item.type, item.id, index]) : null;
        images.push({url, params, label, file, attachment, path, fileId:part.fileId});
    }
    if (item.type === 'userMessage') {
        for (const [i, part] of (Array.isArray(item.content) ? item.content : []).entries()) {
            if (!part) continue;
            if (part.type === 'text') text += part.text || '';
            else if (part.type === 'image' || part.type === 'localImage') add(part,i,part.url,'附图',part.path);
            else text += '〔附件〕';
        }
    } else if (item.type === 'imageGeneration') {
        if (item.status !== 'failed' && (item.result || item.imageRef || item.savedPath || item.fileId)) {
            add(item,0,item.result,'生成的图片',item.savedPath);
            // New app-server versions list the local references used by this
            // generation. These paths are not the generated output or a copy
            // of the original pixels. Offer separate, manual previews only.
            if (requestImagePreview && Array.isArray(item.inputImages)) {
                const seen = new Set([imageFileKey(images[0].path)]);
                for (const input of item.inputImages) {
                    const path = imagePath(input?.path,false,cwd);
                    if (!path || seen.has(imageFileKey(path))) continue;
                    seen.add(imageFileKey(path));
                    images.push({path,label:'参考图',reference:true});
                    if (images.length >= 9) break;
                }
            }
        }
    } else if (item.type === 'imageView') {
        add(item,0,item.url,'查看的图片',item.path);
    } else if (item.type === 'agentMessage') {
        // Markdown image tokens are rendered in place, outside literal code.
        text = item.text || '';
    } else {
        const parts = item.type === 'mcpToolCall' ? item.result?.content :
            item.type === 'dynamicToolCall' ? item.contentItems :
            item.type === 'functionCallOutput' ? item.output : null;
        if (Array.isArray(parts)) for (const [i, part] of parts.entries()) {
            if (['input_image','inputImage','image'].includes(part?.type))
                add(part, i, part.data || part.imageUrl || part.image_url || part.url, '工具返回的图片');
        }
    }
    return {text, images};
}

// Use the card itself as the read token. A late reply from a previous
// conversation cannot release one of the new conversation's two slots.
const imageTasks = new Set(), imageReads = new Set(), offlineCards = new Set();
let imageObserver, previewTarget;
let imageEpoch = 0, imageOffline = false;
function resetImages() {
    ++imageEpoch;
    imageObserver?.disconnect();
    imageObserver = null;
    imageTasks.clear();
    imageReads.clear();
    offlineCards.clear();
    closeImage();
}
function disconnectImages() {
    imageOffline = true;
    cancelFilePreview();
    for (const button of el('transcript').querySelectorAll?.('button.pathPreview') || []) button.disabled = true;
    ++imageEpoch;
    for (const card of imageTasks) card.offline();
    for (const card of imageReads) card.offline();
    imageTasks.clear();
    imageReads.clear();
}
function resumeImages() {
    imageOffline = false;
    for (const button of el('transcript').querySelectorAll?.('button.pathPreview') || []) button.disabled = false;
    for (const card of offlineCards) {
        if (!card.isConnected) continue;
        card.textContent = card.placeholder;
        if (typeof IntersectionObserver !== 'undefined') observeImage(card);
        else enqueueImage(card);
    }
    offlineCards.clear();
}
function closeImage() {
    if (cancelFilePreview()) return true;
    const dialog = el('preview');
    if (!dialog.open) return false;
    dialog.close();
    previewTarget = null;
    el('original').resetGestures?.();
    el('original').removeAttribute('src');
    if (previewObjectUrl) URL.revokeObjectURL(previewObjectUrl);
    previewObjectUrl = null;
    el('original').alt = '';
    el('imageTitle').textContent = '';
    return true;
}
function imageScale(actual) {
    const img = el('original');
    if (img.style) { img.style.width = ''; img.style.height = ''; }
    img.classList.toggle('actual', actual);
    if (!actual) img.parentElement.scrollLeft = img.parentElement.scrollTop = 0;
    el('scaleImage').textContent = actual ? '适应窗口' : '原始尺寸';
}

// Zoom just the picture, keeping the same image point under the fingers.
// The history, compose controls and the WebView itself stay at their normal scale.
function enableImageGestures(img) {
    const canvas = img.parentElement;
    if (!canvas) return;
    const fingers = new Map();
    let lastTap, tap, drag;
    function focus() {
        const [a,b] = fingers.values();
        return b ? {x:(a.x+b.x)/2,y:(a.y+b.y)/2,span:Math.hypot(a.x-b.x,a.y-b.y)} : a;
    }
    function zoom(before, after, ratio) {
        const w = img.naturalWidth, h = img.naturalHeight;
        const cw = canvas.clientWidth, ch = canvas.clientHeight;
        if (!w || !h || !cw || !ch || !Number.isFinite(ratio)) return;
        const fit = Math.min(cw/w,ch/h);
        const scale = img.classList.contains('actual') ? img.clientWidth / w : fit;
        const next = Math.max(Math.min(1,fit),Math.min(Math.max(4,fit*4),scale*ratio));
        if (next <= fit && fit <= 1) return imageScale(false);
        const x = (before.x + canvas.scrollLeft - Math.max(0,(cw-w*scale)/2)) / scale;
        const y = (before.y + canvas.scrollTop - Math.max(0,(ch-h*scale)/2)) / scale;
        img.classList.add('actual');
        img.style.width = w * next + 'px';
        img.style.height = h * next + 'px';
        canvas.scrollLeft = x * next - after.x;
        canvas.scrollTop = y * next - after.y;
        el('scaleImage').textContent = '适应窗口';
    }
    const point = event => {
        const box = canvas.getBoundingClientRect();
        return {x:event.clientX-box.left,y:event.clientY-box.top};
    };
    canvas.onwheel = event => {
        if (!event.deltaY || event.altKey || event.metaKey) return;
        event.preventDefault();
        const p = point(event);
        const delta = event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? canvas.clientHeight : 1);
        zoom(p,p,Math.exp(Math.max(-.5,Math.min(.5,-delta*.002))));
    };
    canvas.ondblclick = event => {
        if (event.button !== 0 || event.sourceCapabilities?.firesTouchEvents) return;
        event.preventDefault();
        if (img.classList.contains('actual')) return imageScale(false);
        const p = point(event);
        const ratio = Math.max(img.naturalWidth/canvas.clientWidth,img.naturalHeight/canvas.clientHeight);
        zoom(p,p,ratio > 1 ? ratio : 2);
    };
    canvas.onpointerdown = event => {
        if (event.pointerType === 'mouse' && event.button === 0 && img.classList.contains('actual') &&
            event.target === img) {
            canvas.setPointerCapture(event.pointerId);
            drag = {id:event.pointerId,...point(event)};
            return;
        }
        if (event.pointerType !== 'touch' || fingers.size >= 2) return;
        canvas.setPointerCapture(event.pointerId);
        const p = point(event);
        fingers.set(event.pointerId,p);
        tap = fingers.size === 1 ? {...p,time:event.timeStamp} : null;
        if (!tap) lastTap = null;
    };
    canvas.onpointermove = event => {
        if (drag && drag.id === event.pointerId) {
            const p = point(event);
            canvas.scrollLeft += drag.x - p.x;
            canvas.scrollTop += drag.y - p.y;
            drag = {id:event.pointerId,...p};
            return;
        }
        if (!fingers.has(event.pointerId)) return;
        const before = focus(), p = point(event);
        fingers.set(event.pointerId,p);
        if (tap && Math.hypot(p.x-tap.x,p.y-tap.y) > 8) tap = null;
        if (fingers.size === 2) {
            const after = focus();
            if (before.span > 4 && after.span > 4) zoom(before,after,after.span/before.span);
        } else {
            canvas.scrollLeft += before.x - p.x;
            canvas.scrollTop += before.y - p.y;
        }
    };
    canvas.onpointerup = event => {
        if (drag?.id === event.pointerId) drag = null;
        if (!fingers.delete(event.pointerId) || !tap || event.timeStamp - tap.time > 300) return;
        if (lastTap && tap.time - lastTap.time < 350 && Math.hypot(tap.x-lastTap.x,tap.y-lastTap.y) < 32) {
            if (img.classList.contains('actual')) imageScale(false);
            else zoom(tap,tap,Math.max(2,img.naturalWidth/canvas.clientWidth,img.naturalHeight/canvas.clientHeight));
            lastTap = null;
        } else lastTap = tap;
        tap = null;
    };
    canvas.onpointercancel = canvas.onlostpointercapture = event => {
        if (drag?.id === event.pointerId) drag = null;
        if (fingers.delete(event.pointerId)) tap = lastTap = null;
    };
    img.resetGestures = () => { fingers.clear(); tap = lastTap = drag = null; };
}
function previewImage(img) {
    const original = el('original');
    original.resetGestures?.();
    previewTarget = img;
    original.src = img.src;
    original.alt = img.alt;
    el('imageTitle').textContent = img.naturalWidth + ' × ' + img.naturalHeight + ' · ' + img.alt;
    imageScale(false);
    if (!el('preview').open) el('preview').showModal();
}
function unwatchImage(card) {
    card.observing = false;
    imageObserver?.unobserve(card);
}
function readImages() {
    if (closed) return disconnectImages();
    while (imageReads.size < 2 && imageTasks.size) {
        const card = imageTasks.values().next().value;
        imageTasks.delete(card);
        unwatchImage(card);
        if (!card.isConnected) continue;
        imageReads.add(card);
        const epoch = imageEpoch;
        card.loadImage().finally(() => {
            if (epoch === imageEpoch && imageReads.delete(card)) readImages();
        });
    }
}
function enqueueImage(card) {
    if (!card.isConnected || imageReads.has(card) || imageTasks.has(card)) return;
    card.imageFailed = false;
    if (closed || imageOffline) return card.offline();
    card.onclick = null;
    card.disabled = true;
    card.textContent = '正在读取图片…';
    imageTasks.add(card);
    readImages();
}
function observeImage(card) {
    if (!imageObserver) imageObserver = new IntersectionObserver((entries, observer) => {
        if (observer !== imageObserver) return;
        for (const {target, isIntersecting} of entries) {
            // Unobserving cannot recall entries already queued for delivery.
            if (!target.observing) continue;
            if (!target.isConnected) unwatchImage(target);
            else if (!isIntersecting) {
                // A fast scroll can leave many never-started requests behind.
                if (imageTasks.delete(target)) target.textContent = target.placeholder;
            } else if (target.showLocal) {
                unwatchImage(target);
                target.showLocal();
            } else enqueueImage(target);
        }
    }, {root:el('transcript'), rootMargin:'320px'});
    card.observing = true;
    imageObserver.observe(card);
}
function imageCard(source, index) {
    const {url, params, label, file} = source;
    if (!url && !params) {
        const preview = pathButton(imagePath(source.path));
        if (preview && source.reference) preview.textContent = '查看参考图（当前文件） · ' + source.path.split('/').pop();
        if (preview) return preview;
        const note = document.createElement('small');
        note.textContent = file ? file + ' · 远端只保留了路径' : label + ' · 远端未提供可预览的图片';
        return note;
    }
    const card = document.createElement('button');
    card.imageSource = source;
    card.type = 'button';
    card.disabled = true;
    card.textContent = card.placeholder = '图片 ' + (index + 1);
    function failed(message, retry = false) {
        card.imageFailed = true;
        // A retained reference may have expired. A fallback must still wait
        // for the user to select it and confirm the exact file.
        if (pathButton(imagePath(card.imageSource?.path),card)) return;
        card.disabled = !retry;
        card.textContent = message + (retry ? ' · 点击重试' : '');
        card.onclick = retry ? () => enqueueImage(card) : null;
    }
    function show(data) {
        const img = document.createElement('img');
        img.alt = label + ' ' + (index + 1);
        img.decoding = 'async';
        img.loading = 'lazy';
        img.onload = () => {
            if (img.parentElement !== card) return;
            card.disabled = false;
            card.title = '点击放大';
            card.onclick = () => previewImage(img);
        };
        img.onerror = () => {
            if (img.parentElement !== card) return;
            if (card.imageSource?.params && !card.loadImage) enableRead();
            if (card.loadImage && (closed || imageOffline)) return card.offline();
            failed('图片解码失败', Boolean(card.loadImage));
        };
        card.replaceChildren(img);
        img.src = data;
    }
    function enableRead() {
        card.offline = () => {
            offlineCards.add(card);
            unwatchImage(card);
            card.showLocal = null;
            card.disabled = true;
            card.onclick = null;
            card.textContent = '连接已断开';
        };
        card.loadImage = async () => {
            const params = card.imageSource.params;
            const epoch = imageEpoch;
            const valid = () => epoch === imageEpoch && imageReads.has(card) && card.isConnected && current?.id === params.threadId;
            try {
                if (!valid()) return;
                const reply = await rpc('thread/images/read', params);
                if (!valid()) return;
                const data = rasterUrl(reply?.url) || rasterUrl(reply?.result);
                if (data) show(data);
                else failed('未读到有效图片', !closed);
            } catch (e) {
                if (!valid()) return;
                if (closed) card.offline();
                else if (e?.code === -32090) failed('图片过大，请在原应用中查看');
                else if (e?.code === -32601) failed('请升级远端 Codex 后查看图片');
                else failed('读取失败', true);
            }
        };
    }
    if (params) enableRead();
    // Browsers can decode data URLs eagerly even with loading="lazy".
    if (typeof IntersectionObserver !== 'undefined') {
        if (url) card.showLocal = () => { card.showLocal = null; show(url); };
        observeImage(card);
    } else if (url) show(url);
    else queueMicrotask(() => enqueueImage(card));
    return card;
}
function sameImage(card, entry) {
    const prev = card?.imageSource;
    if (!prev || prev.label !== entry.label || prev.attachment !== entry.attachment) return false;
    if ((prev.path && entry.path && imageFileKey(prev.path) !== imageFileKey(entry.path)) ||
        (prev.fileId && entry.fileId && prev.fileId !== entry.fileId)) return false;
    const sameRef = JSON.stringify(prev.params) === JSON.stringify(entry.params);
    if (sameRef && prev.url === entry.url && prev.path === entry.path && prev.fileId === entry.fileId) return true;
    // A completed turn may repeat a live item with only a path. Preserve its
    // exact slot even before lazy decoding, but never mix two different keys.
    if (!entry.attachment || (prev.params && entry.params && !sameRef)) return false;
    const pixels = prev.url || card.firstElementChild?.src;
    if ((entry.url && entry.url !== pixels) || (!entry.url && !entry.params && !entry.path && !entry.fileId)) return false;
    // A deferred reference can still supply the pixels after scrolling or
    // reconnecting. Once it fails, let a newly supplied path offer a preview.
    const canRead = prev.params && !entry.url && !card.imageFailed;
    const canDisplay = pixels && (card.firstElementChild || card.observing);
    if (!canRead && !canDisplay) return false;
    card.imageSource = {...prev, params:entry.params || prev.params, path:entry.path || prev.path, fileId:entry.fileId || prev.fileId};
    return true;
}
function renderImages(body, images) {
    if (!images.length && !body.gallery) return;
    const gallery = body.gallery || document.createElement('div');
    // A refresh may add one image or replace a placeholder. Leave the
    // other cards, their decoded pixels and their in-flight reads alone.
    function release(card) {
        unwatchImage(card);
        imageTasks.delete(card);
        imageReads.delete(card);
        offlineCards.delete(card);
        if (previewTarget && card.contains(previewTarget)) closeImage();
    }
    for (let i = 0; i < images.length; i++) {
        const entry = images[i], old = gallery.children[i];
        if (sameImage(old, entry)) continue;
        const next = imageCard(entry, i);
        next.imageSource = entry;
        if (old) { release(old); old.replaceWith(next); }
        else gallery.append(next);
    }
    while (gallery.children.length > images.length) {
        const last = gallery.lastElementChild;
        release(last);
        last.remove();
    }
    if (!images.length) {
        gallery.remove();
        body.gallery = null;
    } else if (!body.gallery) {
        gallery.className = 'gallery';
        body.after(gallery);
        body.gallery = gallery;
    }
    readImages();
}

// Reject oversized rasters before handing potentially tiny compressed files
// to the platform decoder. All accepted input is drawn to a fresh canvas:
// neither a file name/path nor the original metadata leaves this client.
function uploadDimensions(header) {
    const data = new DataView(header);
    if (data.byteLength < 24) return null;
    if (data.getUint32(0) === 0x89504e47 && data.getUint32(4) === 0x0d0a1a0a && data.getUint32(12) === 0x49484452)
        return [data.getUint32(16), data.getUint32(20)];
    if (data.getUint32(0) === 0x52494646 && data.getUint32(8) === 0x57454250 && data.byteLength >= 30) {
        if (data.getUint32(12) === 0x56503858)
            return [1 + (data.getUint32(24, true) & 0xffffff), 1 + (data.getUint32(26, true) >>> 8)];
        if (data.getUint32(12) === 0x5650384c) {
            const size = data.getUint32(21, true);
            return [1 + (size & 0x3fff), 1 + ((size >>> 14) & 0x3fff)];
        }
        if (data.getUint32(12) === 0x56503820)
            return [data.getUint16(26, true) & 0x3fff, data.getUint16(28, true) & 0x3fff];
    }
    if (data.getUint16(0) === 0xffd8) {
        for (let i = 2; i + 8 < data.byteLength && data.getUint8(i) === 0xff;) {
            const marker = data.getUint8(i + 1);
            if (marker === 0xff) { ++i; continue; }
            if (marker >= 0xc0 && marker <= 0xc3) return [data.getUint16(i+7), data.getUint16(i+5)];
            const length = data.getUint16(i+2);
            if (length < 2 || marker === 0xda || marker === 0xd9) break;
            i += length + 2;
        }
    }
    return null;
}
function uploadData(file, header = false) {
    return new Promise((resolve,reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(reader.result);
        reader.onabort = reader.onerror = () => reject(new Error());
        if (header) reader.readAsArrayBuffer(file.slice(0, 512 * 1024));
        else reader.readAsDataURL(file);
    });
}
async function encodeUpload(file) {
    if (!file.size || file.size > 16 * 1024 * 1024) throw Error('单张图片需在 16 MB 以内');
    const size = uploadDimensions(await uploadData(file, true));
    if (!size || !size[0] || !size[1]) throw Error('请使用 PNG、JPEG 或 WebP 图片');
    if (size[0] * size[1] > 32 * 1024 * 1024 || Math.max(...size) > 16384)
        throw Error('图片分辨率过大，请裁剪后再试');
    let image;
    const canvas = document.createElement('canvas');
    try {
        if (typeof createImageBitmap === 'function') image = await createImageBitmap(file);
        else {
            image = new Image();
            image.src = await uploadData(file);
            await image.decode();
        }
        const ctx = canvas.getContext('2d');
        const encode = (type, quality) => new Promise(resolve => canvas.toBlob(resolve, type, quality));
        const fits = blob => blob && blob.size && blob.size <= 336 * 1024 - 24;
        let scale = Math.min(1, 2048 / Math.max(image.width, image.height));
        for (let step = 0; step < 6; ++step, scale *= .75) {
            canvas.width = Math.max(1,Math.round(image.width * scale));
            canvas.height = Math.max(1,Math.round(image.height * scale));
            ctx.imageSmoothingQuality = 'high';
            ctx.drawImage(image, 0, 0, canvas.width, canvas.height);
            // Prefer lossless for text and screenshots. Flatten transparency
            // against white when a JPEG is needed for high-entropy photos.
            let blob = step === 0 && file.type !== 'image/jpeg' ? await encode('image/png') : null;
            if (!fits(blob)) {
                ctx.globalCompositeOperation = 'destination-over';
                ctx.fillStyle = '#fff'; ctx.fillRect(0, 0, canvas.width, canvas.height);
                blob = await encode('image/jpeg', step ? .84 : .91);
            }
            if (fits(blob)) return {url:await uploadData(blob),width:canvas.width,height:canvas.height};
        }
    } catch { /* File errors must not expose provider paths. */ }
    finally { image?.close?.(); canvas.width = canvas.height = 0; }
    throw Error('图片解码或压缩失败，请换一张再试');
}

const attachments = (() => {
    const limit = 4;
    const fullNote = '最多附 4 张图片，请减少选择数量。';
    let files = [], locked = true, batch = null, generation = 0, pickerGeneration = -1;
    function note(text) {
        el('uploadNote').textContent = text;
        el('uploadNote').hidden = !text;
    }
    function lock(value) {
        locked = value;
        el('attach').disabled = locked || !!batch || files.length >= limit;
        for (const button of el('pendingImages').querySelectorAll?.('.discard') || []) button.disabled = locked || !!batch;
    }
    function render() {
        const box = el('pendingImages');
        box.replaceChildren();
        box.hidden = !files.length;
        for (const [index, file] of files.entries()) {
            const slot = document.createElement('div'), img = document.createElement('img');
            const preview = document.createElement('button'), remove = document.createElement('button');
            slot.className = 'draftImage'; preview.type = remove.type = 'button';
            img.alt = '待发送图片 ' + (index + 1); img.src = file.url;
            preview.title = file.width + ' × ' + file.height + ' · 点击预览';
            preview.append(img);
            preview.onclick = () => previewImage(img);
            remove.className = 'discard'; remove.textContent = '×';
            remove.setAttribute('aria-label','移除图片 ' + (index + 1));
            remove.onclick = () => {
                if (locked || batch || files[index] !== file) return;
                files.splice(index, 1); note(''); render(); controls();
            };
            slot.append(preview, remove); box.append(slot);
        }
        lock(locked);
    }
    function restore(saved) {
        ++generation;
        batch = null; files = saved?.slice(0, limit) || [];
        note(''); render();
    }
    async function add(selected) {
        if (locked || !selected?.length) return;
        // Clipboard and drop FileLists expire after the event. Snapshot them
        // now, but only decode one image at a time, including across pastes.
        if (selected.length > limit - files.length - (batch?.queue.length || 0)) {
            if (batch) batch.overflow = true;
            return note(fullNote);
        }
        if (batch) {
            batch.queue.push(...Array.from(selected));
            return;
        }
        const active = batch = {queue:Array.from(selected),overflow:false};
        controls(); lock(locked);
        let failed = 0, reason = '', processed = 0;
        while (active.queue.length) {
            note('正在处理图片 ' + (processed + 1) + ' / ' + (processed + active.queue.length) + '…');
            try {
                const item = await encodeUpload(active.queue[0]);
                if (active !== batch) return;
                files.push(item);
            } catch (error) {
                if (active !== batch) return;
                ++failed; reason = error?.message || '无法读取图片';
            }
            active.queue.shift();
            ++processed;
        }
        batch = null;
        note((failed ? failed + ' 张未添加。' + reason : '') + (active.overflow ? fullNote : ''));
        render(); controls();
    }
    function init() {
        const picker = el('pickImages');
        el('attach').onclick = () => {
            if (locked || batch || files.length >= limit) return;
            pickerGeneration = generation;
            picker.click();
        };
        picker.onchange = () => {
            if (pickerGeneration === generation) void add(picker.files);
            picker.value = '';
        };
        el('compose').onpaste = event => {
            if (!event.clipboardData?.files?.length) return;
            event.preventDefault();
            void add(event.clipboardData.files);
        };
        const clearDrop = () => el('compose').removeAttribute('data-drop');
        document.addEventListener('dragover', event => {
            if (!event.dataTransfer?.types.includes('Files')) return;
            event.preventDefault();
            const accept = !locked && !el('chat').inert;
            event.dataTransfer.dropEffect = accept ? 'copy' : 'none';
            if (accept) el('compose').setAttribute('data-drop','true');
        });
        document.addEventListener('dragleave', event => { if (!event.relatedTarget) clearDrop(); });
        document.addEventListener('drop', event => {
            clearDrop();
            if (!event.dataTransfer?.files?.length) return;
            event.preventDefault();
            if (!el('chat').inert) void add(event.dataTransfer.files);
        });
    }
    return {
        init, lock, restore, clear:() => restore(), snapshot:() => files.slice(),
        get busy() { return !!batch; }, get count() { return files.length; },
        input:(text, saved) => [
            ...(text.trim() ? [{type:'text',text,text_elements:[]}] : []),
            ...saved.map(file => ({type:'image',url:file.url}))
        ]
    };
})();
