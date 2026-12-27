'use strict';
const el = id => document.getElementById(id);
const mobile = matchMedia('(max-width:680px), (max-width:960px) and (max-height:480px)');
const pending = new Map(), rows = new Map(), models = new Map();
const drafts = new Map(), completed = new Set(), unconfirmed = new Map();
let sequence = 0, view = 0, directory = 0, current = null, threadCursor = null, turnCursor = null;
let connected = false, loading = false, sending = false, activeTurn = null, resumed = false;
let startedTurn = null;
let readFailed = false, observedTurn = null;
let threadBusy = false, archived = false, preferencesChanged = false, requestInFlight = false;
let speed = '', speedModel = '';
let transport, closeTransport, closed = false, privateStdio = false;
let deferredImages = true, remoteDrain = false;
let fullHistoryOnly = false, omitExcludeTurns = false, awaitingTurn = false;
let release = Promise.resolve(), writerConflict = false;
let followTimer = 0, followEpoch = 0, joining = null;
const queuedItems = new Map();
let paint = 0, paintDelay = 0, lastPaint = 0, queuedChars = 0, listedArchive = null;
function status(text) { el('status').textContent = text; }
function errorText(e) { return e && e.message || String(e); }
function replyStatus() {
    if (privateStdio) return window.RemoteCodex ? '正在回复 · 请保持连接，关闭面板可能中断任务' :
        '正在回复 · 可关闭面板，请保留本机 SSH 窗口和网络连接';
    return remoteDrain ? '正在回复 · 断开后远端最多继续运行 6 小时' : '正在回复 · 可断开，稍后从历史对话查看进度';
}
function leaveWarning() {
    if (closed) return '';
    if (awaitingTurn || unconfirmed.size) return '远端尚未确认收到这条消息。断开后请先检查历史对话，避免重复发送。仍要断开吗？';
    if (privateStdio && window.RemoteCodex && startedTurn) return '兼容连接断开后，这一轮回复可能中断。仍要断开吗？';
    return '';
}
function controls() {
    const checkSend = unconfirmed.has(current?.id);
    const blocked = readFailed || checkSend;
    el('retryRead').hidden = !connected || !blocked || loading || sending || Boolean(activeTurn);
    el('retryRead').textContent = checkSend ? '核对发送结果' : '重新加载';
    el('send').disabled = blocked || !connected || loading || sending || joining !== null || threadBusy || archived || !el('prompt').value.trim();
    el('stop').hidden = !startedTurn || startedTurn !== activeTurn || !connected;
    el('send').hidden = !el('stop').hidden;
    el('stop').disabled = sending || requestInFlight || startedTurn !== activeTurn;
    el('reviewRequest').hidden = blocked || !connected || archived || resumed || !current?.status?.activeFlags?.includes('waitingOnApproval');
    el('reviewRequest').disabled = loading || sending || joining !== null;
    el('model').disabled = el('effort').disabled = el('speed').disabled = loading || sending || threadBusy || archived || !connected;
    el('prompt').disabled = connected && (loading || sending || archived);
    el('prompt').readOnly = !connected;
    el('cwd').disabled = !connected || sending;
    el('newChat').disabled = !connected || sending || Boolean(activeTurn);
    el('fork').hidden = blocked || !connected || archived || !current || (!writerConflict && !(threadBusy && !activeTurn));
    el('fork').disabled = loading || sending || joining !== null || !el('prompt').value.trim();
}
function rpc(method, params) {
    if (closed) return Promise.reject(new Error('连接已断开'));
    const id = ++sequence;
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => { pending.delete(id); reject(new Error('远端响应超时，请刷新状态后重试。')); }, 60000);
        pending.set(id, { method, resolve, reject, timer });
        Promise.resolve().then(() => transport({id, method, params})).catch(e => {
            clearTimeout(timer); pending.delete(id); reject(e);
        });
    });
}
function stopClient(note) {
    if (closed) return;
    stopFollowing();
    flushItems();
    closed = true; connected = false; renderSpeed(true);
    disconnectImages();
    for (const item of pending.values()) { clearTimeout(item.timer); item.reject(new Error('连接已断开')); }
    pending.clear(); el('approvals').replaceChildren(); controls();
    el('disconnect').disabled = true;
    el('compat').hidden = true;
    el('host').title = '';
    const progress = awaitingTurn || unconfirmed.size ? '发送结果待确认，请先查看历史对话，避免重复发送。'
        : startedTurn ? (privateStdio ? (window.RemoteCodex ? '本轮回复可能中断。' : '请保留 SSH 窗口和网络连接，稍后从历史对话核对进度。') : '请重新打开历史对话查看远端进度。') : '';
    status([note || 'Codex 会话已断开。', progress].filter(Boolean).join(''));
    for (const id of ['refresh','archived','older','moreThreads']) el(id).disabled = true;
    for (const button of el('threads').children) button.disabled = true;
    closeHistoryOverlay();
}
function showHistory(visible) {
    const overlay = visible && mobile.matches;
    if (!visible && el('history').contains(document.activeElement)) el('historyToggle').focus();
    if (overlay && el('chat').contains(document.activeElement)) el('historyToggle').focus();
    el('history').hidden = !visible;
    el('historyBackdrop').hidden = !overlay;
    el('chat').inert = overlay;
    el('historyToggle').textContent = visible ? '收起历史' : '历史对话';
    el('historyToggle').setAttribute('aria-expanded', String(visible));
}
function closeHistoryOverlay() {
    if (!mobile.matches || el('history').hidden) return false;
    showHistory(false);
    return true;
}
function panelBack() {
    if (closeImage()) return true;
    if (!el('history').hidden && el('threadFilter').value && (mobile.matches || document.activeElement === el('threadFilter'))) {
        el('threadFilter').value = ''; filterThreads(); return true;
    }
    if (closeHistoryOverlay()) return true;
    if (!el('threadInfo').open) return false;
    el('threadInfo').open = false;
    return true;
}
el('closeImage').onclick = closeImage;
el('preview').oncancel = e => { e.preventDefault(); closeImage(); };
el('scaleImage').onclick = () => imageScale(!el('original').classList.contains('actual'));
el('historyBackdrop').onclick = closeHistoryOverlay;
document.addEventListener('keydown', event => {
    if (!event.defaultPrevented && event.key === 'Escape' && panelBack()) event.preventDefault();
});
mobile.addEventListener('change', () => showHistory(!mobile.matches));
showHistory(!el('history').hidden);
function setHeading(thread) {
    el('defaultModel').textContent = thread ? '跟随对话' : '远端默认';
    el('threadInfo').hidden = !thread;
    el('welcome').hidden = Boolean(thread);
    el('title').textContent = thread?.name || thread?.preview || '已有对话';
    el('project').textContent = thread?.cwd || '';
}
function newView(thread, isArchived) {
    stopFollowing();
    resetImages();
    codeObserver?.disconnect();
    codeQueue.clear();
    joining = null;
    el('approvals').replaceChildren();
    if (resumed && current && !activeTurn && !unconfirmed.has(current.id)) releaseThread(current.id);
    readFailed = false;
    writerConflict = false;
    const old = current?.id || '';
    if (old !== (thread?.id || '')) speed = '';
    drafts.delete(old);
    if (el('prompt').value || preferencesChanged || (!old && el('cwd').value)) {
        drafts.set(old,{text:el('prompt').value,cwd:el('cwd').value,model:el('model').value,effort:el('effort').value,changed:preferencesChanged});
        if (drafts.size > 30) drafts.delete(drafts.keys().next().value);
    }
    ++view; current = thread; archived = isArchived; activeTurn = startedTurn = null; resumed = false;
    completed.clear(); cancelAnimationFrame(paint); clearTimeout(paintDelay);
    paint = paintDelay = lastPaint = 0; queuedItems.clear(); queuedChars = 0;
    threadBusy = thread?.status?.type === 'active'; turnCursor = null; preferencesChanged = false;
    el('threadInfo').open = false; setHeading(thread);
    el('jump').hidden = true;
    el('cwdRow').hidden = Boolean(thread); el('older').hidden = true;
    el('messages').replaceChildren(); rows.clear(); el('prompt').value = ''; el('cwd').value = '';
    for (const button of el('threads').children) {
        button.setAttribute('aria-current', String(button.dataset.id === thread?.id));
        button.updateNote();
    }
    if (mobile.matches) showHistory(false);
    const draft = drafts.get(thread?.id || '');
    if (draft) {
        el('prompt').value = draft.text; el('cwd').value = draft.cwd;
    }
    if (draft?.changed) {
        preferencesChanged = true; el('model').value = draft.model;
        reasoning(draft.effort); renderSpeed();
    } else chooseDefaults();
    controls();
}
const speedLabels = new Map([['priority','Fast 快速'],['ultrafast','Ultrafast 极速']]);
function availableSpeeds(model) {
    if (!Array.isArray(model?.serviceTiers)) return [];
    return Array.from(speedLabels.keys()).filter(id => model.serviceTiers.some(tier => tier?.id === id));
}
function renderSpeed(reset = false) {
    const id = el('model').value, model = models.get(id);
    const choices = availableSpeeds(model), visible = !closed && choices.length > 0;
    if (reset || !visible || speedModel !== id || (speed !== 'default' && !choices.includes(speed))) speed = '';
    speedModel = id;
    el('speedRow').hidden = !visible;
    el('actions').setAttribute('data-speed',String(visible));
    el('speed').replaceChildren(new Option('跟随远端',''), new Option('标准','default'),
        ...choices.map(tier => new Option(speedLabels.get(tier),tier)));
    el('speed').value = speed;
    const note = el('speedNote');
    let text = '';
    if (!closed && !archived) {
        if (speedLabels.has(speed)) text = '本对话持续加速，可能增加用量或费用。';
        else if (speed === 'default') text = '本对话使用标准速度，不更改远端设置。';
        else if (visible && speedLabels.has(model?.defaultServiceTier)) text = '此模型默认加速，可能增加用量。可选择标准速度。';
        else if (model && !visible) text = '此模型未提供加速选项。';
        else if (!id && Array.from(models.values()).some(m => availableSpeeds(m).length)) text = '选择支持 Fast 的模型后可调速。';
    }
    note.textContent = text; note.hidden = !text;
    note.setAttribute('data-accelerated',String(speedLabels.has(speed)));
}
function changeSpeed() {
    const next = el('speed').value;
    if (el('speed').disabled || el('speedRow').hidden) return;
    if (next && next !== 'default') {
        if (!availableSpeeds(models.get(el('model').value)).includes(next)) return renderSpeed(true);
        if (!confirm('开启 ' + speedLabels.get(next) + ' 可能增加额度消耗或费用。仅影响本面板当前对话，切换模型或对话后恢复跟随远端。确认开启？')) {
            el('speed').value = speed;
            return;
        }
    }
    speed = next; renderSpeed();
}
function defaultEffort(model) {
    const effort = model?.defaultReasoningEffort;
    return effort && model.supportedReasoningEfforts?.some(item => item.reasoningEffort === effort) ? effort : '';
}
function reasoning(wanted) {
    const model = models.get(el('model').value);
    const choices = model?.supportedReasoningEfforts || [];
    const effort = defaultEffort(model);
    el('effort').replaceChildren(new Option(effort ? '默认 ' + effort : current ? '跟随对话' : '远端默认', ''));
    for (const item of choices) el('effort').add(new Option(item.reasoningEffort, item.reasoningEffort));
    if (choices.some(item => item.reasoningEffort === wanted)) el('effort').value = wanted;
}
function chooseDefaults() {
    if (preferencesChanged) return;
    const id = current?.model || '';
    el('model').value = models.has(id) ? id : '';
    reasoning(current?.reasoningEffort || '');
    renderSpeed();
}
function syncPreferences(thread) {
    if (!current || thread.id !== current.id) return;
    if ('model' in thread) current.model = thread.model;
    if ('reasoningEffort' in thread) current.reasoningEffort = thread.reasoningEffort;
    // Keep an unsent selection, but never turn an old snapshot into an override.
    chooseDefaults();
}
async function getModels() {
    let cursor = null;
    const seen = new Set();
    do {
        const result = await rpc('model/list', {limit:50, cursor});
        for (const model of result.data || []) {
            if (!model.model || models.has(model.model) || model.hidden) continue;
            models.set(model.model, model);
            el('model').add(new Option(model.displayName || model.model, model.model));
        }
        cursor = result.nextCursor;
        if (seen.has(cursor)) break;
        seen.add(cursor);
    } while (cursor);
    chooseDefaults();
}
function filterThreads() {
    const terms = el('threadFilter').value.toLowerCase().trim().split(/\s+/).filter(Boolean);
    const buttons = el('threads').children;
    let shown = 0;
    for (const button of buttons) {
        button.hidden = !terms.every(term => button.searchText.includes(term));
        if (!button.hidden) ++shown;
    }
    el('filterStatus').textContent = !terms.length || !buttons.length ? '' :
        shown ? '已加载的 ' + buttons.length + ' 条中匹配 ' + shown + ' 条' :
        threadCursor ? '已加载的对话中没有匹配项。' : '没有匹配项，请换个关键词。';
    el('moreThreads').textContent = terms.length ? '加载更多继续查找' : '加载更多对话';
}
function updateCurrentNote() {
    if (!current) return;
    for (const button of el('threads').children) {
        if (button.dataset.id === current.id) button.updateNote(threadBusy);
    }
}
el('threadFilter').oninput = filterThreads;
function threadButton(t, isArchived) {
    const button = document.createElement('button');
    button.dataset.id = t.id;
    button.searchText = [t.name,t.preview,t.cwd].join('\n').toLowerCase();
    const name = document.createElement('span'), note = document.createElement('b');
    const label = (t.forkedFromId ? '分支 · ' : '') + (t.name || t.preview || '未命名对话');
    name.append(note, label);
    let busy = t.status?.type === 'active';
    button.updateNote = (active = busy) => {
        busy = active;
        note.textContent = unconfirmed.has(t.id) ? '待核对 · ' :
            current?.id !== t.id && drafts.get(t.id)?.text ? '草稿 · ' :
            !isArchived && busy ? '进行中 · ' : '';
    };
    button.updateNote(current?.id === t.id ? threadBusy : busy);
    const when = new Date(t.updatedAt * 1000);
    const dated = t.updatedAt && Number.isFinite(when.getTime());
    button.title = [label, t.cwd, dated && when.toLocaleString()].filter(Boolean).join('\n');
    button.append(name);
    button.setAttribute('aria-current', String(current?.id === t.id));
    if (dated) {
        const time = document.createElement('time');
        time.dateTime = when.toISOString();
        const now = new Date();
        time.textContent = when.toDateString() === now.toDateString() ?
            String(when.getHours()).padStart(2,'0') + ':' + String(when.getMinutes()).padStart(2,'0') :
            (when.getFullYear() === now.getFullYear() ? '' : when.getFullYear() + '/') + (when.getMonth()+1) + '/' + when.getDate();
        button.append(time);
    }
    const sub = document.createElement('small'); sub.textContent = t.cwd || ''; button.append(sub);
    button.onclick = () => {
        if (activeTurn || sending) {
            closeHistoryOverlay();
            status(startedTurn ? '请先等待当前回复结束，或点「停止生成」后切换对话。' : '当前对话正在运行，请稍后切换。');
        } else void openThread(t, isArchived);
    };
    return button;
}
function rememberCurrent() {
    if (!current || el('archived').checked || listedArchive !== false) return;
    const nav = el('threads');
    if (!nav.childElementCount) nav.replaceChildren();
    for (const button of Array.from(nav.children)) {
        if (button.dataset.id === current.id) button.remove();
        else button.setAttribute('aria-current', 'false');
    }
    nav.prepend(threadButton(current, false));
    filterThreads();
}
async function listThreads(append = false) {
    const generation = ++directory, isArchived = el('archived').checked;
    const nav = el('threads');
    if (listedArchive !== isArchived) {
        nav.replaceChildren(); threadCursor = null; el('moreThreads').hidden = true; listedArchive = isArchived; filterThreads();
    }
    el('moreThreads').disabled = true;
    el('listStatus').textContent = '正在读取历史…';
    try {
        const params = {limit:30, cursor:append ? threadCursor : null, archived:isArchived,
            sortKey:'updated_at', sourceKinds:['cli','vscode','appServer'], modelProviders:[]};
        const result = await rpc('thread/list', params);
        if (closed || generation !== directory) return;
        el('listStatus').textContent = '';
        const fragment = document.createDocumentFragment();
        const ids = new Set(append ? Array.from(nav.children, b => b.dataset.id) : []);
        // A new thread might not appear in the server index until its first turn is persisted.
        const data = result.data || [];
        for (const t of append || isArchived ? data : [...unconfirmed.values(), ...data]) {
            if (!t.id || ids.has(t.id)) continue;
            ids.add(t.id); fragment.append(threadButton(t, isArchived));
        }
        if (append) nav.append(fragment); else nav.replaceChildren(fragment);
        if (!nav.childElementCount) nav.textContent = isArchived ? '没有已归档的对话。' : '此账号还没有可见的 Codex 对话。';
        threadCursor = result.nextCursor; el('moreThreads').hidden = !threadCursor;
        filterThreads();
    } catch (e) { if (generation === directory) el('listStatus').textContent = '读取历史失败 · ' + errorText(e); }
    finally { if (generation === directory) el('moreThreads').disabled = closed; }
}
function message(id, kind, text, replace = true, parent = el('messages')) {
    if (!id || !['userMessage','agentMessage'].includes(kind)) return;
    let body = rows.get(id);
    if (!body) {
        const row = document.createElement('article'), label = document.createElement('strong');
        row.className = kind === 'userMessage' ? 'user' : 'assistant'; label.textContent = kind === 'userMessage' ? '你' : 'Codex';
        body = document.createElement('div'); body.className = 'markdown';
        const bar = document.createElement('div'); bar.className = 'messageBar';
        const copy = copyControl('复制原文', () => body.mdSource);
        copy.title = '复制 Markdown 原文';
        bar.append(label, copy); body.copyButton = copy;
        row.append(bar, body); parent.append(row); rows.set(id, body);
    }
    const source = replace ? text : (body.mdSource || '') + text;
    body.copyButton.hidden = !source;
    renderMarkdown(body, source);
    return body;
}
function atLatest(box) { return box.scrollHeight - box.scrollTop - box.clientHeight < 70; }
function updateJump() { el('jump').hidden = !current || atLatest(el('transcript')); }
el('transcript').onscroll = updateJump;
el('jump').onclick = () => { el('transcript').scrollTop = el('transcript').scrollHeight; updateJump(); };
if (typeof ResizeObserver !== 'undefined') {
    new ResizeObserver(() => {
        if (el('jump').hidden) el('transcript').scrollTop = el('transcript').scrollHeight;
        updateJump();
    }).observe(el('transcript'));
}
function flushItems() {
    cancelAnimationFrame(paint); clearTimeout(paintDelay); paint = paintDelay = 0;
    if (!queuedItems.size) return;
    lastPaint = Date.now();
    const box = el('transcript'), pinned = atLatest(box);
    for (const [id, item] of queuedItems) message(id, item.kind, item.parts.join(''), item.replace);
    queuedItems.clear(); queuedChars = 0;
    if (pinned) box.scrollTop = box.scrollHeight;
    updateJump();
}
function queueItem(id, kind, text, replace) {
    if (!id || (!replace && !text)) return;
    if (replace || !queuedItems.has(id)) queuedItems.set(id, {kind, replace, parts:[]});
    queuedItems.get(id).parts.push(text);
    queuedChars += text.length;
    // Background tabs may suspend animation frames. Bound queued text there too.
    if (queuedChars >= 65536 || queuedItems.size >= 64) flushItems();
    else if (!paint && !paintDelay) {
        // Batch token deltas; item/completed and disconnect always flush synchronously.
        const interval = (rows.get(id)?.mdSource?.length || 0) > 16384 ? 200 : 75;
        const delay = lastPaint + interval - Date.now();
        if (delay > 0) paintDelay = setTimeout(() => { paintDelay = 0; paint = requestAnimationFrame(flushItems); }, delay);
        else paint = requestAnimationFrame(flushItems);
    }
}
function renderItem(item, parent, turnId) {
    if (!item?.id) return;
    const {text, images} = itemContent(item, current?.id, turnId);
    if (!images.length && !['userMessage','agentMessage'].includes(item.type)) return;
    const body = message(item.id, item.type === 'userMessage' ? 'userMessage' : 'agentMessage', text, true, parent);
    renderImages(body, images);
}
async function turnPage(threadId, cursor) {
    const params = {threadId, limit:12, sortDirection:'desc', cursor};
    if (deferredImages) {
        try {
            return await rpc('thread/turns/list', {...params, itemsView:'summary', deferImages:true});
        } catch (e) {
            if (e.code !== -32602 && !/deferImages|itemsView|unknown variant .summary/i.test(errorText(e))) throw e;
            deferredImages = false;
        }
    }
    return rpc('thread/turns/list', {...params, itemsView:'full'});
}
async function loadTurns(thread, earlier, generation, follow = false) {
    const box = el('transcript');
    const epoch = followEpoch;
    if (!follow) el('older').disabled = true;
    try {
        let turns, cursor = null;
        try {
            if (!fullHistoryOnly) {
                const page = await turnPage(thread.id, earlier ? turnCursor : null);
                turns = (page.data || []).slice().reverse(); cursor = page.nextCursor;
            }
        } catch (e) {
            if (/not materialized/i.test(errorText(e))) turns = [];
            else if (e.code === -32601 || /method not found|unknown (method|variant)|thread\/turns\/list.*requires experimentalApi/i.test(errorText(e))) fullHistoryOnly = true;
            else throw e;
        }
        if (!turns) turns = (await rpc('thread/read', {threadId:thread.id, includeTurns:true})).thread.turns || [];
        if (closed || generation !== view || thread.id !== current?.id || (follow && epoch !== followEpoch)) return;
        const initialHeight = box.scrollHeight, initialTop = box.scrollTop, pinned = atLatest(box);
        const fragment = document.createDocumentFragment();
        for (const turn of turns) for (const item of turn.items || []) renderItem(item, fragment, turn.id);
        if (earlier) el('messages').prepend(fragment); else el('messages').append(fragment);
        // Polling the newest page must not reset older history pagination.
        if (!follow) { turnCursor = cursor; el('older').hidden = !cursor; }
        if (earlier) box.scrollTop = initialTop + box.scrollHeight - initialHeight;
        else if (!follow || pinned) box.scrollTop = box.scrollHeight;
        updateJump();
        if (!earlier) return turns[turns.length - 1];
    } finally { if (!follow && generation === view) el('older').disabled = closed; }
}
function lastTurnStatus(turn) {
    if (turn?.status === 'failed') {
        const detail = turn.error?.message || '';
        if (/requires a newer version of Codex/i.test(detail)) return '上轮失败 · 请更新远端 Codex，或选择其他模型。';
        return detail ? '上轮失败 · ' + detail.slice(0,240) : '上轮失败，请检查远端 Codex。';
    }
    if (turn?.status === 'interrupted') return '上轮记录为已中断 · 可在原应用核对进度。';
    return turn?.status === 'completed' ? '本轮已完成 · 可继续此对话' : '可继续此对话';
}
async function openThread(t, isArchived) {
    if (closed || sending || activeTurn || joining !== null) return;
    const same = current?.id === t.id && archived === isArchived;
    if (same && loading) return;
    if (same) {
        stopFollowing();
        closeHistoryOverlay();
    } else newView(t, isArchived);
    const generation = view;
    loading = true; controls(); status('正在读取对话…');
    try {
        const {thread} = await rpc('thread/read', {threadId:t.id, includeTurns:false});
        if (closed || generation !== view || activeTurn) return;
        current = thread; threadBusy = thread.status?.type === 'active'; setHeading(thread); chooseDefaults();
        const last = await loadTurns(thread, false, generation, same && rows.size > 0);
        if (!closed && generation === view && !activeTurn) {
            readFailed = false;
            const checked = unconfirmed.delete(thread.id);
            if (checked && !threadBusy) releaseThread(thread.id);
            updateCurrentNote();
            status(isArchived ? '已归档 · 可查看历史' : threadBusy ? observingStatus() :
                checked ? '已刷新。请核对最后一条消息，再决定是否重发。' : lastTurnStatus(last));
            if (threadBusy && !isArchived) followThread(thread.id, generation);
        }
    } catch (e) {
        if (!closed && generation === view && !activeTurn) {
            readFailed = true;
            status('读取对话失败 · ' + errorText(e));
        }
    }
    finally { if (generation === view) { loading = false; controls(); } }
}
function observingStatus() {
    const flags = current?.status?.activeFlags || [];
    if (flags.includes('waitingOnApproval')) return '远端正在等待操作确认。';
    if (flags.includes('waitingOnUserInput')) return '请在原 Codex 窗口补充信息。';
    return '远端正在回复，进度会自动刷新。';
}
function stopFollowing() {
    clearTimeout(followTimer);
    ++followEpoch;
}
function followThread(id, generation) {
    stopFollowing();
    const epoch = followEpoch;
    const observing = () => epoch === followEpoch && !closed && generation === view && id === current?.id && threadBusy;
    followTimer = setTimeout(async () => {
        if (!observing()) return;
        try {
            const {thread} = await rpc('thread/read',{threadId:id,includeTurns:false});
            if (!observing()) return;
            const last = await loadTurns(thread, false, generation, true);
            if (!observing()) return;
            current.status = thread.status;
            threadBusy = thread.status?.type === 'active';
            updateCurrentNote();
            if (!threadBusy) {
                syncPreferences(thread);
                el('approvals').replaceChildren();
                if (resumed && !activeTurn) releaseThread(id);
                status(lastTurnStatus(last)); controls(); return;
            }
            status(observingStatus());
            controls();
        } catch (e) { if (observing()) status('暂时无法刷新进度 · '+errorText(e)); }
        if (observing()) followThread(id, generation);
    }, 3000);
}
async function refreshFinishedThread(thread) {
    stopFollowing();
    const epoch = followEpoch;
    try {
        const [read,last] = await Promise.all([
            rpc('thread/read', {threadId:thread.id, includeTurns:false}),
            loadTurns(thread, false, view, true)
        ]);
        if (epoch === followEpoch && !threadBusy && !sending) {
            syncPreferences(read.thread);
            status(lastTurnStatus(last));
        }
    } catch (e) { if (epoch === followEpoch) status('刷新对话失败 · ' + errorText(e)); }
}
function releaseThread(threadId) {
    resumed = false;
    release = rpc('thread/unsubscribe',{threadId}).catch(() => {});
}
function writerBusy(e) { return /active writer|already.*writ|thread.*in use/i.test(errorText(e)); }
async function attachThread(method, params) {
    // Older Codex releases reject this field during parameter validation.
    // Retry only that explicit rejection, never a timeout or a submitted turn.
    const {excludeTurns, ...legacy} = params;
    if (!excludeTurns || omitExcludeTurns) return rpc(method, legacy);
    try { return await rpc(method, params); }
    catch (e) {
        if (![-32600, -32602].includes(e.code) || !/excludeTurns.*requires experimentalApi|unknown field .?excludeTurns/i.test(errorText(e))) throw e;
        omitExcludeTurns = true;
        return rpc(method, legacy);
    }
}
async function resumeThread(params) {
    try { return await attachThread('thread/resume', params); }
    catch (error) {
        if (!writerBusy(error)) throw error;
        // Another panel may have just unsubscribed. Only retry acquiring the thread, never a submitted turn.
        await new Promise(resolve => setTimeout(resolve, 1500));
        return attachThread('thread/resume', params);
    }
}
async function sendTurn(fork = false) {
    const input = el('prompt').value;
    if (!input.trim() || (fork ? el('fork').disabled || el('fork').hidden : el('send').disabled)) return;
    const source = current, generation = view, conflict = writerConflict;
    sending = true; controls();
    try {
        await release;
        if (!resumed || fork) {
            if (current && !fork) {
                const read = await rpc('thread/read',{threadId:current.id,includeTurns:false});
                if (read.thread.status?.type === 'active') {
                    current.status = read.thread.status; threadBusy = true;
                    followThread(current.id, generation);
                    throw new Error(observingStatus());
                }
                syncPreferences(read.thread);
            }
            const params = current ? {threadId:current.id,excludeTurns:true} : {};
            if (!current && el('cwd').value.trim()) params.cwd = el('cwd').value.trim();
            if (!current && el('model').value) params.model = el('model').value;
            const result = !current ? await rpc('thread/start', params)
                : fork ? await attachThread('thread/fork', params) : await resumeThread(params);
            if (generation !== view) return;
            if (fork) {
                if (!result.thread?.id || result.thread.id === current.id) throw new Error('未创建新分支，消息没有发送。');
                if (resumed) releaseThread(current.id);
                el('approvals').replaceChildren();
                renderSpeed(true);
            }
            current = result.thread; resumed = true; writerConflict = false; threadBusy = false;
            setHeading(current); el('cwdRow').hidden = true;
        }
        stopFollowing();
        const params = {threadId:current.id, input:[{type:'text', text:input, text_elements:[]}]};
        const model = el('model').value;
        if (model && (preferencesChanged || speed || fork)) params.model = model;
        if ((preferencesChanged || fork) && model) {
            // Omitting effort on a resumed thread reuses its previous value, even after a model change.
            const effort = el('effort').value || defaultEffort(models.get(model));
            if (effort) params.effort = effort;
        }
        // Never persist this panel's preference in the original IDE or CLI thread.
        if (speed && speedModel === params.model) params.serviceTierForTurn = speed;
        awaitingTurn = true; observedTurn = null;
        let result;
        try {
            result = await rpc('turn/start',params);
        } catch (e) {
            // This writer can receive the turn notification before the RPC reply.
            // Missing both is ambiguous. Never repeat the write automatically.
            if (closed || generation !== view) return;
            if (e.code != null) {
                if (!source || fork) {
                    releaseThread(current.id);
                    current = source; writerConflict = conflict;
                    setHeading(source); el('cwdRow').hidden = Boolean(source);
                    threadBusy = source?.status?.type === 'active';
                    if (threadBusy) followThread(source.id, generation);
                }
                throw e;
            }
            if (!observedTurn) {
                unconfirmed.set(current.id, current);
                drafts.delete(source?.id || '');
                rememberCurrent();
                status('未收到发送确认。请先核对远端记录，避免重复发送。');
                return;
            }
            result = {turn:observedTurn};
        }
        awaitingTurn = false;
        if (closed || generation !== view) return;
        preferencesChanged = false;
        if (params.model) current.model = params.model;
        if (params.effort) current.reasoningEffort = params.effort;
        drafts.delete(source?.id || '');
        if (el('prompt').value === input) el('prompt').value = '';
        if (!current.preview) current.preview = input.slice(0,100);
        setHeading(current);
        if (result.turn && result.turn.status === 'inProgress' && !completed.has(result.turn.id)) {
            activeTurn = startedTurn = result.turn.id; threadBusy = true;
            status(replyStatus());
        }
        rememberCurrent();
    } catch (e) {
        if (!closed && generation === view) {
            if (current && writerBusy(e)) {
                writerConflict = true; status('另一个 Codex 客户端正持有原对话。可在新分支中发送，或等原客户端释放后重试。');
            } else status(errorText(e));
        }
    }
    finally { awaitingTurn = false; observedTurn = null; if (generation === view) { sending = false; controls(); } }
}
function serverRequest(msg) {
    const p = msg.params || {}, method = msg.method;
    if (!current || p.threadId !== current.id || (!resumed && joining !== current.id)) return;
    if (method === 'item/commandExecution/requestApproval' || method === 'item/fileChange/requestApproval') {
        if (Array.from(el('approvals').children).some(card => card.dataset.request === String(msg.id))) return;
        const detail = [p.command, p.cwd, p.grantRoot, p.reason].filter(v => typeof v === 'string').join('\n');
        const card = document.createElement('section'), question = document.createElement('strong'), context = document.createElement('pre');
        question.textContent = method.includes('commandExecution') ? '允许远端执行本次命令？' : '允许远端执行本次文件修改？';
        context.textContent = detail || '远端未提供更多说明。';
        card.append(question, context); card.dataset.request = String(msg.id);
        for (const [label,decision] of [['拒绝','decline'],['允许这一次','accept']]) {
            const choice = document.createElement('button'); choice.type = 'button'; choice.textContent = label;
            choice.onclick = async () => {
                if (closed || !card.isConnected || current?.id !== p.threadId || (!resumed && joining !== p.threadId)) return;
                card.remove();
                try { await transport({id:msg.id, result:{decision}}); }
                catch (e) { stopClient(errorText(e)); }
            };
            card.append(choice);
        }
        el('approvals').append(card);
    } else {
        status('这项交互需要在远端 Codex 客户端处理。');
    }
}
function receive(msg) {
    if (closed || !msg || typeof msg !== 'object') return;
    if (msg.id !== undefined) {
        if (msg.method) { serverRequest(msg); return; }
        const wait = pending.get(msg.id); if (!wait) return;
        pending.delete(msg.id); clearTimeout(wait.timer);
        if (msg.error) { const e = new Error(msg.error.message || '远端请求失败'); e.code = msg.error.code; wait.reject(e); }
        else wait.resolve(msg.result); return;
    }
    const p = msg.params || {};
    if (msg.method === 'serverRequest/resolved') {
        for (const card of el('approvals').children) if (card.dataset.request === String(p.requestId)) card.remove();
        return;
    }
    if (!current || p.threadId !== current.id) return;
    if (!resumed && joining !== current.id && msg.method !== 'thread/status/changed' && msg.method !== 'thread/name/updated') return;
    if (msg.method === 'item/agentMessage/delta') {
        queueItem(p.itemId, 'agentMessage', p.delta || '', false); return;
    }
    if (msg.method === 'item/started' || msg.method === 'item/completed') {
        flushItems();
        const box = el('transcript'), pinned = atLatest(box);
        renderItem(p.item, el('messages'), p.turnId);
        if (pinned) box.scrollTop = box.scrollHeight;
        updateJump();
        return;
    }
    if (msg.method === 'turn/started') {
        if (completed.has(p.turn.id)) return;
        if (awaitingTurn) observedTurn = p.turn;
        activeTurn = p.turn.id; threadBusy = true; status(replyStatus());
    }
    else if (msg.method === 'turn/completed') {
        if (completed.has(p.turn.id) || (activeTurn && activeTurn !== p.turn.id)) return;
        if (awaitingTurn) observedTurn = p.turn;
        completed.add(p.turn.id);
        if (completed.size > 64) completed.delete(completed.values().next().value);
        activeTurn = startedTurn = null; threadBusy = false;
        stopFollowing();
        flushItems();
        const box = el('transcript'), pinned = atLatest(box);
        for (const item of p.turn.items || []) renderItem(item, el('messages'), p.turn.id);
        if (pinned) box.scrollTop = box.scrollHeight;
        updateJump();
        el('approvals').replaceChildren();
        if (resumed) releaseThread(p.threadId);
        status(p.turn.status === 'interrupted' ? '已停止生成' : lastTurnStatus(p.turn));
    } else if (msg.method === 'thread/status/changed') {
        current.status = p.status;
        const wasBusy = threadBusy;
        threadBusy = Boolean(activeTurn) || p.status?.type === 'active';
        if (!resumed && !loading && !sending && !archived && threadBusy) {
            status(observingStatus());
            if (!wasBusy) followThread(current.id, view);
        }
        if (!archived && !threadBusy && wasBusy && !loading && !sending) {
            el('approvals').replaceChildren();
            if (resumed) releaseThread(p.threadId);
            void refreshFinishedThread(current);
            status('正在刷新最新回复…');
        }
    } else if (msg.method === 'thread/name/updated') {
        current.name = p.threadName; el('title').textContent = current.name || current.preview || '已有对话';
        rememberCurrent(); return;
    } else if (msg.method === 'error') { status(p.error?.message || '远端 Codex 返回错误'); return; }
    else return;
    updateCurrentNote(); controls();
}
async function initialize(label) {
    el('hostName').textContent = label || '';
    el('compat').textContent = privateStdio ? (window.RemoteCodex ? '需保持连接' : '需保留 SSH') :
        remoteDrain ? '可后台运行 6 小时' : '可后台运行';
    el('host').title = privateStdio ? (window.RemoteCodex ? '当前版本需要保持面板打开。' :
        '兼容模式下，关闭网页后本机 SSH 最多保留 6 小时。断网或关闭 SSH 会影响任务。') :
        '消息经远端确认后可断开，重连时从历史对话查看进度。';
    try {
        const clientInfo = {name:'remotedesk',title:'RemoteDesk',version:'1'};
        try {
            await rpc('initialize',{clientInfo,capabilities:{experimentalApi:true}});
        } catch (e) {
            if (![-32600,-32602].includes(e.code) || !/experimentalApi|capabilities/i.test(errorText(e))) throw e;
            deferredImages = false;
            await rpc('initialize',{clientInfo,capabilities:{}});
        }
        await transport({method:'initialized',params:{}});
        if (closed) return;
        connected = true; el('compat').hidden = false;
        status(privateStdio ? el('host').title : '已连接 · 选择历史对话或开始新对话'); controls();
        await Promise.all([listThreads(), getModels().catch(e => { if (!closed) status('模型列表暂不可用，可用远端默认模型。'+errorText(e)); })]);
    } catch (e) { stopClient('无法连接远端 Codex · '+errorText(e)); }
}
el('compose').onsubmit = e => { e.preventDefault(); void sendTurn(); };
el('fork').onclick = () => { void sendTurn(true); };
el('prompt').oninput = controls;
el('prompt').onkeydown = e => { if (!e.isComposing && e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); void sendTurn(); } };
el('model').onchange = () => {
    preferencesChanged = Boolean(el('model').value);
    speed = '';
    if (!preferencesChanged) chooseDefaults();
    else { reasoning(''); renderSpeed(true); }
};
el('effort').onchange = () => { preferencesChanged = true; };
el('speed').onchange = changeSpeed;
el('newChat').onclick = () => {
    if (el('newChat').disabled) return;
    if (el('archived').checked) {
        el('archived').checked = false;
        void listThreads();
    }
    newView(null,false); loading = false;
    status('新对话会保存在远端系统账号下。'); controls(); el('prompt').focus();
};
el('refresh').onclick = () => { void listThreads(); if (current && !sending && !activeTurn) void openThread(current,archived); };
el('retryRead').onclick = () => { if (current) void openThread(current,archived); };
el('archived').onchange = () => { void listThreads(); };
el('moreThreads').onclick = () => { void listThreads(true); };
el('older').onclick = () => {
    const generation = view;
    if (current) loadTurns(current,true,generation).catch(e => { if (!closed && generation === view) status(errorText(e)); });
};
el('historyToggle').onclick = () => showHistory(el('history').hidden);
el('reviewRequest').onclick = async () => {
    if (!current || el('reviewRequest').disabled || el('reviewRequest').hidden) return;
    const id = current.id, generation = view;
    joining = id; controls();
    try {
        await attachThread('thread/resume',{threadId:id,excludeTurns:true});
        if (generation === view) resumed = true;
        else if (current?.id !== id && !closed) await rpc('thread/unsubscribe',{threadId:id});
    } catch (e) { if (!closed && generation === view) status('请在原 Codex 窗口处理本次确认 · '+errorText(e)); }
    finally { if (generation === view) { joining = null; controls(); } }
};
el('stop').onclick = async () => {
    if (!current || !activeTurn || el('stop').disabled) return;
    requestInFlight = true; controls(); status('正在停止生成…');
    try { await rpc('turn/interrupt',{threadId:current.id,turnId:activeTurn}); }
    catch(e) { status(errorText(e)); }
    finally { requestInFlight=false; controls(); }
};
el('disconnect').onclick = async () => {
    const warning = leaveWarning();
    if (warning && !confirm(warning)) return;
    stopClient('已断开。');
    try { await closeTransport(); } catch { /* The SSH transport may already have closed. */ }
};
window.codexClosed = stopClient;
let wire;
function connectWire(label, accept, pong) {
    wire = new CodexWire(accept, (stdio, drain) => {
        remoteDrain = Boolean(drain);
        privateStdio = stdio && !remoteDrain;
        void initialize(label);
    }, receive, data => {
        Promise.resolve().then(() => pong(data)).catch(e => stopClient(errorText(e)));
    }, () => stopClient('已离开远端 Codex 后台服务'), id => {
        const request = pending.get(id);
        if (!['thread/images/read','thread/turns/list','thread/read'].includes(request?.method)) return false;
        receive({id,error:{code:-32090,message:'远端返回的图片或对话过大，请在原应用中查看。'}});
        return true;
    });
}
if (window.RemoteCodex) {
    window.codexBack = panelBack;
    transport = msg => { if (!window.RemoteCodex.send(JSON.stringify(msg))) throw new Error('SSH 未就绪或发送队列已满。'); };
    closeTransport = () => window.RemoteCodex.close();
    window.codexConnected = (label, accept) => connectWire(label, accept, data => {
        if (!window.RemoteCodex.pong(data)) throw new Error('无法发送 Codex 心跳。');
    });
    let lastChunk = -1;
    window.codexOutput = (base64, sequence) => {
        try {
            if (sequence <= lastChunk) return;
            if (lastChunk >= 0 && sequence !== lastChunk + 1) throw new Error('Codex 消息接收不完整，请重新连接。');
            lastChunk = sequence;
            wire.push(base64);
        } catch (e) { stopClient(errorText(e)); window.RemoteCodex.close(); }
        finally { window.RemoteCodex.ack(sequence); }
    };
    window.RemoteCodex.ready();
} else {
    const token = location.hash.slice(1);
    const post = async (name, data) => {
        const response = await fetch('/api/'+name,{method:'POST',cache:'no-store',credentials:'omit',keepalive:name === 'close',
            headers:{Authorization:'Bearer '+token,'Content-Type':'application/json'},body:JSON.stringify(data)});
        if (!response.ok) {
            const detail = await response.json().catch(() => ({}));
            throw new Error(detail.error || (response.status === 409 ? '此面板已在其他标签页打开。请返回原标签页，或从 RemoteDesk 重新打开。' :
                response.status === 410 ? 'SSH 已结束。请核对目标系统、SSH 登录和 Codex 安装。' : '本机面板请求失败（HTTP '+response.status+'）'));
        }
        return response.json();
    };
    transport = msg => post('send',msg);
    closeTransport = () => post('close',{});
    (async () => {
        try {
            const info = await post('open',{});
            connectWire(info.label, info.accept, data => post('pong',data));
            window.addEventListener('beforeunload', e => {
                if (leaveWarning()) { e.preventDefault(); e.returnValue = true; }
            });
            window.addEventListener('pagehide', e => { if (!e.persisted && !closed) void closeTransport().catch(() => {}); });
            while (!closed) {
                const batch = await post('events',{});
                for (const bytes of batch.wire || []) wire.push(bytes);
                if (batch.closed) stopClient(batch.error);
            }
        } catch (e) {
            stopClient(errorText(e));
            if (wire) void closeTransport().catch(() => {});
        }
    })();
}
