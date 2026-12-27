'use strict';

// Only display raster bytes returned by Codex. A path, file ID or Markdown
// URL is never a reason to read an arbitrary file or contact a web server.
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

function itemContent(item, threadId, turnId) {
    const images = [];
    let text = '';
    function add(part, index, value, label, path) {
        const ref = part.imageRef;
        let params;
        if (threadId && turnId && ref && ref.turnId === turnId && ref.itemId === item.id && ref.index === index) {
            params = {threadId, turnId, itemId:item.id, index};
            if (typeof ref.sourceKey === 'string' && ref.sourceKey.length <= 1024) params.sourceKey = ref.sourceKey;
        }
        const url = rasterUrl(value);
        const file = typeof path === 'string' ? path.split(/[\\/]/).pop() : '';
        const attachment = item.type === 'userMessage' && threadId && turnId && item.id ?
            JSON.stringify([threadId, turnId, item.id, index]) : null;
        images.push({url, params, label, file, attachment});
    }
    if (item.type === 'userMessage') {
        for (const [i, part] of (Array.isArray(item.content) ? item.content : []).entries()) {
            if (!part) continue;
            if (part.type === 'text') text += part.text || '';
            else if (part.type === 'image' || part.type === 'localImage') add(part,i,part.url,'附图',part.path);
            else text += '〔附件〕';
        }
    } else if (item.type === 'imageGeneration') {
        if (item.result || item.imageRef || item.savedPath || item.fileId)
            add(item,0,item.result,'生成的图片',item.savedPath);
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
const imageTasks = new Set(), imageReads = new Set();
let imageObserver, previewTarget;
function resetImages() {
    imageObserver?.disconnect();
    imageObserver = null;
    imageTasks.clear();
    imageReads.clear();
    closeImage();
}
function disconnectImages() {
    for (const card of imageTasks) card.offline();
    for (const card of imageReads) card.offline();
    imageTasks.clear();
    imageReads.clear();
}
function closeImage() {
    const dialog = el('preview');
    if (!dialog.open) return false;
    dialog.close();
    previewTarget = null;
    el('original').removeAttribute('src');
    el('original').alt = '';
    el('imageTitle').textContent = '';
    return true;
}
function imageScale(actual) {
    const img = el('original');
    img.classList.toggle('actual', actual);
    if (!actual) img.parentElement.scrollLeft = img.parentElement.scrollTop = 0;
    el('scaleImage').textContent = actual ? '适应窗口' : '原始尺寸';
}
function previewImage(img) {
    const original = el('original');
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
        card.loadImage().finally(() => {
            if (imageReads.delete(card)) readImages();
        });
    }
}
function enqueueImage(card) {
    if (!card.isConnected || imageReads.has(card) || imageTasks.has(card)) return;
    if (closed) return card.offline();
    card.onclick = null;
    card.disabled = true;
    card.textContent = '正在读取图片…';
    imageTasks.add(card);
    readImages();
}
function observeImage(card) {
    imageObserver ??= new IntersectionObserver((entries, observer) => {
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
        const note = document.createElement('small');
        note.textContent = file ? file + ' · 远端只保留了路径' : label + ' · 远端未提供可预览的图片';
        return note;
    }
    const card = document.createElement('button');
    card.type = 'button';
    card.disabled = true;
    card.textContent = card.placeholder = '图片 ' + (index + 1);
    function failed(message, retry = false) {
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
            if (img.parentElement === card) failed('图片解码失败', Boolean(params) && !closed);
        };
        card.replaceChildren(img);
        img.src = data;
    }
    if (params) {
        card.offline = () => { unwatchImage(card); failed('连接已断开'); };
        const valid = () => imageReads.has(card) && card.isConnected && current?.id === params.threadId;
        card.loadImage = async () => {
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
    // Browsers can decode data URLs eagerly even with loading="lazy".
    if (typeof IntersectionObserver !== 'undefined') {
        if (url) card.showLocal = () => show(url);
        observeImage(card);
    } else if (url) show(url);
    else queueMicrotask(() => enqueueImage(card));
    return card;
}
function sameImage(card, entry) {
    const prev = card?.imageSource;
    if (!prev || prev.file !== entry.file || prev.label !== entry.label || prev.attachment !== entry.attachment) return false;
    const sameRef = JSON.stringify(prev.params) === JSON.stringify(entry.params);
    if (sameRef && prev.url === entry.url) return true;
    // Live user messages contain the bytes, history often only their reference.
    // Reuse a decoded attachment for that exact content slot, never a changed key.
    if (!entry.attachment || card.disabled || !card.firstElementChild || (prev.params && entry.params && !sameRef))
        return false;
    return entry.url ? entry.url === card.firstElementChild.src : Boolean(entry.params);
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
        if (previewTarget && card.contains(previewTarget)) closeImage();
    }
    for (let i = 0; i < images.length; i++) {
        const entry = images[i], old = gallery.children[i];
        if (sameImage(old, entry)) {
            // A repeated inline event has no sourceKey. Retain the last known one.
            if (entry.params) old.imageSource = entry;
            continue;
        }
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
