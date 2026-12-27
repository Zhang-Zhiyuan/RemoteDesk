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
        images.push({url, params, label, file});
    }
    if (item.type === 'userMessage') {
        for (const [i, part] of (item.content || []).entries()) {
            if (part.type === 'text') text += part.text;
            else if (part.type === 'image' || part.type === 'localImage') add(part,i,part.url,'附图',part.path);
            else text += '〔附件〕';
        }
    } else if (item.type === 'imageGeneration') {
        if (item.result || item.imageRef || item.savedPath || item.fileId)
            add(item,0,item.result,'生成的图片',item.savedPath);
    } else if (item.type === 'imageView') {
        add(item,0,item.url,'查看的图片',item.path);
    } else if (item.type === 'agentMessage') {
        text = (item.text || '').replace(/!\[([^\]\n]{0,256})\]\((data:image\/[^)\s]+)\)/gi, (_, alt, url) => {
            add({}, images.length, url, alt || '回复图片');
            return '';
        });
    } else {
        const parts = item.type === 'mcpToolCall' ? item.result?.content :
            item.type === 'dynamicToolCall' ? item.contentItems :
            item.type === 'functionCallOutput' ? item.output : null;
        if (Array.isArray(parts)) for (const part of parts) {
            if (['input_image','inputImage','image'].includes(part?.type))
                add(part, images.length, part.data || part.imageUrl || part.image_url || part.url, '工具返回的图片');
        }
    }
    return {text, images};
}

const imageTasks = [];
let imageObserver, imageReads = 0;
function resetImages() {
    imageObserver?.disconnect();
    imageTasks.length = 0;
    closeImage();
}
function closeImage() {
    const dialog = el('preview');
    if (!dialog.open) return false;
    dialog.close();
    el('original').removeAttribute('src');
    return true;
}
function imageScale(actual) {
    el('original').classList.toggle('actual', actual);
    el('scaleImage').textContent = actual ? '适应窗口' : '原始尺寸';
}
function previewImage(img) {
    const original = el('original');
    original.src = img.src;
    original.alt = img.alt;
    el('imageTitle').textContent = img.naturalWidth + ' × ' + img.naturalHeight + ' · ' + img.alt;
    imageScale(false);
    el('preview').showModal();
}
function readImages() {
    while (imageReads < 2 && imageTasks.length) {
        const card = imageTasks.shift();
        if (!card.isConnected || !card.waiting || closed) continue;
        card.waiting = false;
        imageReads++;
        card.loadImage().finally(() => { imageReads--; readImages(); });
    }
}
function enqueueImage(card) {
    if (card.waiting || closed) return;
    card.waiting = true;
    card.disabled = true;
    card.textContent = '正在读取图片…';
    imageTasks.push(card);
    readImages();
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
    card.textContent = '图片 ' + (index + 1);
    function show(data) {
        const img = document.createElement('img');
        img.alt = label + ' ' + (index + 1);
        img.decoding = 'async';
        img.loading = 'lazy';
        img.onload = () => {
            card.disabled = false;
            card.title = '点击放大';
            card.onclick = () => previewImage(img);
        };
        img.onerror = () => { card.textContent = '图片数据不完整，无法预览'; };
        img.src = data;
        card.replaceChildren(img);
    }
    if (url) show(url);
    else {
        card.loadImage = async () => {
            try {
                const reply = await rpc('thread/images/read', params);
                if (!card.isConnected || current?.id !== params.threadId) return;
                const data = rasterUrl(reply?.url || reply?.result);
                if (data) show(data);
                else card.textContent = '远端没有提供可预览的图片';
            } catch (e) {
                if (!card.isConnected) return;
                if (e.code === -32090) {
                    card.textContent = '图片过大，请在原应用中查看';
                } else if (closed || e.code === -32601) {
                    card.textContent = closed ? '连接已断开' : '请升级远端 Codex 后查看图片';
                } else {
                    card.disabled = false;
                    card.textContent = '读取失败 · 点击重试';
                    card.onclick = () => enqueueImage(card);
                }
            }
        };
        if (typeof IntersectionObserver === 'undefined') queueMicrotask(() => enqueueImage(card));
        else {
            imageObserver ??= new IntersectionObserver(entries => {
                for (const entry of entries) if (entry.isIntersecting) {
                    imageObserver.unobserve(entry.target);
                    enqueueImage(entry.target);
                }
            }, {root:el('transcript'), rootMargin:'320px'});
            imageObserver.observe(card);
        }
    }
    return card;
}
function renderImages(body, images) {
    if (!images.length) return;
    const old = body.gallery;
    // Polling and item/completed repeat items. Keep decoded images in place.
    if (old && old.sources.length === images.length && images.every((entry,i) => {
        const prev = old.sources[i];
        return entry.url === prev.url && entry.file === prev.file &&
            JSON.stringify(entry.params) === JSON.stringify(prev.params);
    })) return;
    if (old) {
        for (const card of old.children) imageObserver?.unobserve(card);
        old.remove();
    }
    const gallery = document.createElement('div');
    gallery.className = 'gallery';
    gallery.sources = images;
    gallery.append(...images.map(imageCard));
    body.after(gallery);
    body.gallery = gallery;
}
