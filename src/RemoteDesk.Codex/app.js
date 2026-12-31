'use strict';
// WebView 80–85 can parse these assets but predates replaceChildren.
if (typeof Element !== 'undefined' && !Element.prototype.replaceChildren) {
    Element.prototype.replaceChildren = function (...nodes) {
        this.textContent = '';
        this.append(...nodes);
    };
}
const el = id => document.getElementById(id);
const mobile = matchMedia('(max-width:680px), (max-width:960px) and (max-height:480px)');
const pending = new Map(), rows = new Map(), models = new Map();
const drafts = new Map(), completed = new Set(), unconfirmed = new Map();
let sequence = 0, view = 0, directory = 0, current = null, threadCursor = null, turnCursor = null;
let historyHead = null, historyRevision = 0;
const historyPageSize = 6, historyWarnings = new Map();
let historyLimit = historyPageSize;
let connected = false, loading = false, sending = false, activeTurn = null, resumed = false;
let startedTurn = null;
let readFailed = false, observedTurn = null;
let threadBusy = false, archived = false, preferencesChanged = false;
const interrupts = new Map();
let speed = '', speedModel = '';
let transport, closeTransport, closed = false, privateStdio = false;
let connectionEpoch = 0, reconnecting = false, initializedOnce = false;
let deferredImages = true, remoteDrain = false;
let fullHistoryOnly = false, omitExcludeTurns = false, awaitingTurn = false;
let release = Promise.resolve(), writerConflict = false;
let followTimer = 0, followEpoch = 0, joining = null;
const queuedItems = new Map();
let paint = 0, paintDelay = 0, lastPaint = 0, queuedChars = 0, listedArchive = null;
function status(text) { el('status').textContent = text; }
function errorText(e) { return e && e.message || String(e); }
// A single wire can carry many conversations. Keep background work separate
// from the visible transcript, and never acquire a writer just to observe it.
const tasks = new Map();
let detachedTimer = 0;
const questionMethod = 'item/tool/requestUserInput';
const isQuestion = msg => msg.method === questionMethod;
const waitsForInput = thread => thread?.status?.activeFlags?.includes('waitingOnUserInput');
const waitsForApproval = thread => thread?.status?.activeFlags?.includes('waitingOnApproval');
const hasQuestion = () => Array.from(el('approvals').children).some(card => card.dataset?.question);
const asyncCard = () => Array.from(el('approvals').children).find(card => card.dataset?.question === 'async');
const isAsyncQuestion = item => item?.type === 'agentMessage' &&
    (item.delivery === 'async' || (Array.isArray(item.questions) && item.questions.length > 0));
const answeredAsync = new Set();
let openingQuestion = null;
function clearRequests() {
    openingQuestion = null;
    CodexQuestions.close();
    el('approvals').replaceChildren();
}
function taskLabel(task) {
    if (task.done) return task.done === 'completed' ? '已完成' : task.done === 'failed' ? '失败' :
        task.done === 'interrupted' ? '已停止' : '查看进度';
    if (!connected) return '待恢复';
    if ([...task.approvals.values()].some(isQuestion) || waitsForInput(task.thread)) return '待回答';
    if (task.approvals.size || waitsForApproval(task.thread)) return '待确认';
    if (task.asyncItem) return '可回复';
    return task.check ? '核对中' : '进行中';
}
function renderTasks() {
    const strip = el('taskStrip');
    const other = [...tasks.values()].filter(t => t.thread.id !== current?.id);
    strip.hidden = !other.length;
    const buttons = other.map(task => {
        const b = document.createElement('button'), badge = document.createElement('b');
        b.type = 'button';
        badge.textContent = taskLabel(task);
        b.dataset.attention = String(['待确认','待回答','失败'].includes(badge.textContent));
        const thread = task.thread;
        const name = thread.name || thread.preview || thread.cwd || '未命名对话';
        b.title = badge.textContent + ' · ' + name;
        b.append(badge, name);
        b.disabled = !connected || sending || joining !== null;
        b.onclick = () => { if (tasks.get(thread.id) === task) void openThread(thread, false); };
        return b;
    });
    strip.replaceChildren(...buttons);
    for (const button of el('threads').children) button.updateNote();
}
function trackTurn(thread, turnId) {
    const previous = tasks.get(thread.id);
    if (previous?.turnId === turnId && !previous.done) return previous;
    const task = {thread, turnId, live:true, approvals:new Map(), output:new Map(), generated:new Map()};
    // A request can precede both turn/started and the turn/start reply.
    for (const card of el('approvals').children) {
        const msg = card.request;
        if (msg?.params?.threadId === thread.id && msg.params.turnId === turnId) task.approvals.set(msg.id,msg);
    }
    tasks.set(thread.id,task);
    renderTasks();
    return task;
}
function finishTask(task, result) {
    if (!task || task.done) return;
    task.done = result || 'unknown';
    if (result === 'failed' || result === 'interrupted') task.generated.clear();
    task.asyncItem = null;
    task.approvals.clear();
    // While turn/start is pending, an earlier turn on this same thread can
    // finish first. Let the submitter release only after its reply arrives.
    if (task.live && !closed && connected && !(awaitingTurn && current?.id === task.thread.id))
        releaseThread(task.thread.id);
    task.live = false;
    if (task.thread.id === current?.id && !loading) tasks.delete(task.thread.id);
    // Bound unread completed cards even during a long session.
    const finished = [...tasks.values()].filter(t => t.done);
    if (finished.length > 8) tasks.delete(finished[0].thread.id);
    renderTasks();
}
function backgroundEvent(task, method, p) {
    if (task.done) return;
    if (method === 'item/completed' && p.turnId === task.turnId && (isAsyncQuestion(p.item) || p.item?.type === 'userMessage'))
        task.asyncItem = isAsyncQuestion(p.item) ? p.item : null;
    else if (method === 'thread/name/updated') task.thread.name = p.threadName;
    else if (method === 'thread/status/changed') task.thread.status = p.status;
    else if (method === 'turn/completed' && task.turnId === p.turn?.id) {
        // The history reader can lag the final notification.
        for (const item of p.turn.items || [])
            cacheOutput(task,'item/completed',{threadId:p.threadId,turnId:p.turn.id,item});
        finishTask(task, p.turn.status); return;
    } else return;
    renderTasks();
}
// An image can be reduced to a path or a reference in the final turn or
// history. Only fill an existing generation slot with compatible metadata.
function fillGeneration(image, previous) {
    if (!image?.attachment || image.attachment.length > 4096 || (image.path && !imagePath(image.path)) ||
        (image.fileId != null && (typeof image.fileId !== 'string' || image.fileId.length > 1024))) return;
    if (image.url) return image;
    if (!previous || image.attachment !== previous.attachment || !(image.path || image.fileId || image.params) ||
        (image.path && previous.path && imageFileKey(image.path) !== imageFileKey(previous.path)) ||
        (image.fileId && previous.fileId && image.fileId !== previous.fileId) ||
        (image.params && previous.params && image.params.sourceKey !== previous.params.sourceKey)) return;
    return {...image, url:previous.url, path:image.path || previous.path, fileId:image.fileId || previous.fileId,
        params:image.params || previous.params};
}
let generationOrder = 0;
function cacheGeneration(task, item, completed) {
    const prior = task.generated.get(item.id);
    task.generated.delete(item.id);
    if (!completed || typeof item.id !== 'string' || item.id.length > 1024 ||
        item.type !== 'imageGeneration' || (item.status && item.status !== 'completed')) return;
    const [source] = itemContent(item,task.thread.id,task.turnId,task.thread.cwd).images;
    const image = fillGeneration(source, prior?.image);
    if (!image) return;
    task.generated.set(item.id,{image, order:++generationOrder});
    // Across all live and unread tasks keep at most four rasters and 8 MiB
    // of encoded data. The task owns them, so eviction of a task frees them too.
    const held = [];
    for (const t of tasks.values()) for (const [id,entry] of t.generated) held.push({t,id,...entry});
    held.sort((a,b) => b.order - a.order);
    let size = 0;
    for (const [i,entry] of held.entries()) {
        size += entry.image.url.length;
        if (i >= 4 || size > 8 * 1024 * 1024) entry.t.generated.delete(entry.id);
    }
}
// Some app-server versions persist only completed items. Cache a bounded
// text tail for a running turn so switching away cannot split a live reply.
function cacheOutput(task, method, p) {
    if (task.done || (p.turnId && task.turnId !== p.turnId)) return;
    if (p.threadId === task.thread.id && p.turnId === task.turnId && p.item?.id &&
        (method === 'item/started' || method === 'item/completed') &&
        (p.item.type === 'imageGeneration' || task.generated.has(p.item.id)))
        cacheGeneration(task,p.item,method === 'item/completed');
    const delta = method === 'item/agentMessage/delta';
    if (!delta && (p.item?.type !== 'agentMessage' || !['item/started','item/completed'].includes(method))) return;
    const id = delta ? p.itemId : p.item.id;
    if (!id) return;
    const prior = task.output.get(id);
    if (delta && prior === null) return;
    const value = delta ? (prior || '') + (p.delta || '') : (p.item.text || '');
    task.output.set(id,value.length <= 262144 ? value : null);
    if (task.output.size > 4) task.output.delete(task.output.keys().next().value);
}
function restoreTask(task, last) {
    task.thread = current;
    task.check = false;
    // A reconnect only observes history. Only the exact turn we started
    // may be interrupted, never work that a different client began later.
    task.observed = !task.live && threadBusy && last?.id === task.turnId && last.status === 'inProgress';
    const show = task.live && !task.done &&
        !(last?.id === task.turnId && ['completed','interrupted','failed'].includes(last.status));
    if (!show && !task.done && (!threadBusy || task.live)) finishTask(task,last?.id === task.turnId ? last.status : 'unknown');
    const box = el('transcript'), pinned = atLatest(box);
    for (const [id,text] of task.output) {
        const history = rows.get(id)?.mdSource || '';
        const sameTurn = last?.id === task.turnId;
        if (text && (!history || ((show || sameTurn) && text.length > history.length && text.startsWith(history))))
            message(id,'agentMessage',text,true,el('messages'));
    }
    if (last && last.id === task.turnId && !['failed','interrupted'].includes(last.status)) {
        for (const [id,entry] of task.generated) {
            const item = last.items?.find(i => i?.id === id);
            const body = rows.get(id), card = body?.gallery?.children[0];
            if (item?.type !== 'imageGeneration' || (item.status && item.status !== 'completed') ||
                body?.imageTurn !== task.turnId || body.imageKind !== item.type ||
                card?.imageSource?.url || card?.firstElementChild?.src) {
                task.generated.delete(id);
                continue;
            }
            const image = fillGeneration(card?.imageSource,entry.image);
            if (!image) { task.generated.delete(id); continue; }
            // Preserve any identity fields first supplied by this history page.
            entry.image = image;
            const inputs = Array.from(body.gallery.children).slice(1).map(card => card.imageSource);
            renderImages(body,[image,...inputs]);
        }
    }
    if (pinned) box.scrollTop = box.scrollHeight;
    if (show) {
        activeTurn = startedTurn = task.turnId;
        resumed = threadBusy = true;
        for (const request of task.approvals.values()) serverRequest(request);
        if (task.asyncItem) showAsyncQuestion(task.asyncItem, task.turnId);
    } else if (task.done) {
        threadBusy = current.status?.type === 'active' && last?.status === 'inProgress' && last.id !== task.turnId;
        tasks.delete(current.id);
    }
    renderTasks();
}
function stoppableTurn() {
    if (startedTurn && startedTurn === activeTurn) return startedTurn;
    const task = tasks.get(current?.id);
    return threadBusy && !loading && !readFailed && task?.observed && !task.done ? task.turnId : null;
}
function observeDetached() {
    clearTimeout(detachedTimer);
    const candidates = [...tasks.values()].filter(t => !t.live && !t.done && t.thread.id !== current?.id);
    if (!candidates.length || !connected) return;
    const epoch = connectionEpoch;
    detachedTimer = setTimeout(async () => {
        for (const task of candidates) {
            const id = task.thread.id;
            if (!connected || epoch !== connectionEpoch) return;
            if (id === current?.id || task.done || tasks.get(id) !== task) continue;
            try {
                const {thread} = await rpc('thread/read',{threadId:id,includeTurns:false});
                if (epoch !== connectionEpoch || id === current?.id || tasks.get(id) !== task) continue;
                task.thread = thread; task.check = false;
                if (thread.status?.type !== 'active') {
                    const latest = fullHistoryOnly ? null : (await turnPage(id,null,{statusOnly:true})).data?.[0];
                    if (epoch !== connectionEpoch || id === current?.id || tasks.get(id) !== task) continue;
                    finishTask(task,latest?.id === task.turnId ? latest.status : 'unknown');
                } else renderTasks();
            } catch { task.check = true; }
        }
        if (connected && epoch === connectionEpoch) observeDetached();
    },5000);
}
function replyStatus() {
    if (privateStdio) return window.RemoteCodex ? '正在回复 · 请保持连接，关闭面板可能中断任务' :
        '正在回复 · 可关闭面板，请保留本机 SSH 窗口和网络连接';
    return remoteDrain ? '正在回复 · 断开后远端最多继续运行 6 小时' : '正在回复 · 可断开，稍后从历史对话查看进度';
}
function leaveWarning() {
    if (closed) return '';
    if (quota.submitted()) return '重置卡的使用结果尚未确认。断开后请先核对远端额度，避免重复使用。仍要断开吗？';
    if (awaitingTurn || unconfirmed.size) return '远端尚未确认收到这条消息。断开后请先检查历史对话，避免重复发送。仍要断开吗？';
    if (privateStdio && window.RemoteCodex && (startedTurn || [...tasks.values()].some(t => !t.done))) return '兼容连接断开后，进行中的回复可能中断。仍要断开吗？';
    return '';
}
function controls() {
    const checkSend = unconfirmed.has(current?.id);
    const blocked = readFailed || checkSend;
    el('retryRead').hidden = !connected || !blocked || loading || sending || Boolean(activeTurn);
    el('retryRead').textContent = checkSend ? '核对发送结果' : '重新加载';
    const noInput = attachments.busy || (!el('prompt').value.trim() && !attachments.count);
    el('send').disabled = blocked || !connected || loading || sending || joining !== null || threadBusy || archived || noInput;
    const interruptible = stoppableTurn();
    el('stop').hidden = !interruptible || !connected;
    el('send').hidden = !el('stop').hidden;
    el('stop').disabled = sending || el('stop').hidden || interrupts.get(current?.id) === interruptible;
    const asking = threadBusy && waitsForInput(current);
    el('reviewRequest').hidden = blocked || !connected || !threadBusy || archived || (!asking && !waitsForApproval(current)) ||
        (asking ? hasQuestion() : resumed);
    el('reviewRequest').textContent = asking ? '查看并回答问题' : '查看待确认的操作';
    el('reviewRequest').disabled = loading || sending || joining !== null;
    el('model').disabled = el('effort').disabled = el('speed').disabled = loading || sending || threadBusy || archived || !connected;
    el('prompt').disabled = connected && (loading || sending || archived);
    el('prompt').readOnly = !connected;
    attachments.lock(el('prompt').readOnly || el('prompt').disabled);
    el('cwd').disabled = !connected || sending;
    el('newChat').disabled = !connected || sending || joining !== null;
    for (const button of el('taskStrip').children) button.disabled = el('newChat').disabled;
    el('fork').hidden = blocked || !connected || archived || !current || asking || hasQuestion() ||
        (!writerConflict && !(threadBusy && !activeTurn && !tasks.has(current.id)));
    el('fork').disabled = loading || sending || joining !== null || noInput;
}
function rpc(method, params) {
    if (closed || (reconnecting && !connected && method !== 'initialize')) return Promise.reject(new Error('连接已断开'));
    const id = ++sequence;
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => { pending.delete(id); reject(new Error('远端响应超时，请刷新状态后重试。')); }, 60000);
        pending.set(id, { method, resolve, reject, timer });
        Promise.resolve().then(() => pending.has(id) && transport({id, method, params})).catch(e => {
            clearTimeout(timer); pending.delete(id); reject(e);
        });
    });
}
// Account state belongs to this SSH session, never a thread or local storage.
// A delayed reply from a different account must not re-enable an old button.
const quota = (() => {
    const dialog = el('quotaPanel'), toggle = el('quotaToggle'), refresh = el('quotaRefresh');
    let epoch = 0, openings = 0, snapshot = null, checked = 0, reading = false, submitting = false;
    let selection = null, notice = '', noticeAccount, problem = '', timer = 0;
    let refreshDue = Infinity, lastRead = 0, rechecks = 0, waiting = false;
    // Keep each unresolved operation in memory for this panel. A changed
    // count can be the consequence of a lost reply, not a new operation.
    const attempts = new Map(), spent = new Map();
    const key = (account, id) => JSON.stringify([account, id]);
    const matches = (data, op) => data && data.accountId === op.account &&
        (op.account != null || data.cards.some(card => card.id === op.id));
    const unresolved = () => [...attempts.values()].some(op => matches(snapshot, op));
    const retryDelays = [5000, 20000, 60000];
    const uncertain = '上次使用结果未确认。请先核对额度和卡数量，系统不会自动重试。';
    const automatic = {id:null, title:'由 Codex 选择一张可用卡', description:'远端只提供了可用数量。', expiresAt:null};
    function when(seconds) {
        const date = new Date(seconds * 1000);
        return date.toLocaleString('zh-CN', {year:'numeric',month:'2-digit',day:'2-digit',
            hour:'2-digit',minute:'2-digit',hour12:false});
    }
    function resetTime(seconds) {
        if (!seconds) return '未提供重置时间';
        const minutes = Math.ceil((seconds * 1000 - Date.now()) / 60000);
        if (minutes <= 0) return '已到重置时间，等待远端更新';
        const left = minutes >= 1440 ? Math.floor(minutes / 1440) + ' 天 ' + Math.floor(minutes % 1440 / 60) + ' 小时'
            : minutes >= 60 ? Math.floor(minutes / 60) + ' 小时 ' + minutes % 60 + ' 分' : minutes + ' 分钟';
        return when(seconds) + ' 重置 · 还剩 ' + left;
    }
    function node(name, text) {
        const item = document.createElement(name);
        if (text) item.textContent = text;
        return item;
    }
    function eligible(state, id) {
        if (spent.has(key(state.accountId,id))) return false;
        return id === null ? state.countOnly && !!state.accountId : state.cards.some(card => card.id === id &&
            (!card.expiresAt || card.expiresAt * 1000 > Date.now()));
    }
    function render() {
        const data = snapshot, main = data?.primary, host = el('hostName').textContent;
        toggle.disabled = !connected;
        el('quotaBadge').textContent = main && !problem ? CodexQuota.percent(main.remaining) : '';
        toggle.title = data?.windows.length && !problem ? data.windows.map(w => w.name + '剩余 ' + CodexQuota.percent(w.remaining) + ' · ' +
            resetTime(w.resetsAt)).join('\n') : '查看远端额度和重置卡';
        if (!dialog.open) return;
        refresh.disabled = !connected || reading || submitting;
        el('quotaAccount').textContent = [host, data?.plan, data?.balance ? '额外点数 ' + data.balance : ''].filter(Boolean).join(' · ');
        const result = notice || (!submitting && unresolved() ? uncertain : '');
        el('quotaResult').hidden = !result;
        el('quotaResult').textContent = result;
        el('quotaState').textContent = !connected ? '连接已断开，重连后重新获取。' :
            submitting ? '正在核对并使用重置卡…' : reading && !data ? '正在查询远端额度…' : problem ||
            (data?.ordinaryUsageAllowed === false ? '远端账号当前无法使用常规额度。' : '');
        el('quotaStamp').textContent = checked ? '按本机时间显示 · 更新于 ' + new Date(checked).toLocaleTimeString('zh-CN') : '';
        const windows = el('quotaWindows');
        windows.replaceChildren();
        el('quotaResets').hidden = !data;
        el('quotaCards').replaceChildren();
        el('quotaConfirm').hidden = !selection;
        el('quotaCards').hidden = !!selection;
        el('quotaSubmit').disabled = !selection || reading || submitting || !connected;
        if (!data) return;
        for (const w of data.windows) {
            const section = node('section'), heading = node('div'), bar = node('progress');
            section.className = 'quotaWindow';
            bar.max = 100; bar.value = w.remaining;
            bar.setAttribute('aria-label',w.name + '剩余额度');
            heading.append(node('strong',w.name), node('b','剩余 ' + CodexQuota.percent(w.remaining)));
            section.append(heading,bar,node('p',resetTime(w.resetsAt)));
            windows.append(section);
        }
        if (!data.windows.length) windows.append(node('p','远端未提供周期额度。请检查远端 Codex 的登录方式。'));
        el('quotaCount').textContent = waiting ? '同步中' : data.availableCount === null ? '未提供' : data.availableCount + ' 张可用';
        if (waiting) {
            el('quotaCards').append(node('p','正在等待远端更新卡片信息，请稍后刷新。'));
            return;
        }
        const cards = data.countOnly && data.accountId ? [automatic] : data.cards;
        if (!cards.length) el('quotaCards').append(node('p', data.availableCount === null ?
            '远端未返回重置卡信息，请确认远端 Codex 版本和 ChatGPT 登录状态。' :
            data.countOnly ? '远端只返回了数量，无法核对账号。请更新远端 Codex 后重试。' :
            data.availableCount ? '暂无可操作的卡，请刷新后核对。' : '当前没有可用的重置卡。'));
        for (const card of cards) {
            const retry = attempts.has(key(data.accountId,card.id));
            const row = node('div'), detail = node('div'), button = node('button',retry ? '重试上次请求' : '使用重置卡');
            row.className = 'quotaCard';
            detail.append(node('strong',card.title), node('p',card.description),
                node('p',card.expiresAt ? when(card.expiresAt) + ' 到期' : '未提供到期时间'));
            button.type = 'button';
            button.disabled = reading || submitting || !!problem || !eligible(data, card.id);
            button.onclick = () => {
                if (!dialog.open || data !== snapshot || button.disabled || selection || !connected || submitting || reading) return;
                if (!eligible(data,card.id)) { expired(); return; }
                selection = card;
                el('quotaReview').textContent = [host,card.title,card.expiresAt ? when(card.expiresAt) + ' 到期' : '',
                    retry ? '重试将沿用上次请求编号。' : ''].filter(Boolean).join(' · ');
                render(); schedule();
                el('quotaCancel').focus();
            };
            row.append(detail, button);
            el('quotaCards').append(row);
        }
    }
    function expired() {
        selection = null;
        notice = '这张重置卡已到期，未提交。';
        noticeAccount = snapshot.accountId;
        el('quotaBody').scrollTop = 0;
        void read();
    }
    function updated() {
        // The details dialog may be closed, reviewing a card or awaiting an
        // older read. Only a new full read can consume this notification.
        if (!connected || closed) return;
        const target = Math.max(Date.now() + 750, lastRead + 15000);
        if (refreshDue <= target) return;
        refreshDue = target;
        schedule();
    }
    function schedule() {
        clearTimeout(timer);
        if (!connected || closed || submitting || reading) return;
        const now = Date.now();
        if (selection) {
            if (selection.expiresAt) {
                const left = selection.expiresAt * 1000 - now;
                timer = setTimeout(() => {
                    if (selection && !eligible(snapshot,selection.id)) expired();
                    else schedule();
                }, Math.min(left, 2147483647));
            }
            return;
        }
        let due = Math.min(refreshDue,dialog.open ? now + 60000 : Infinity);
        for (const w of snapshot?.windows || []) {
            if (w.resetsAt && w.resetsAt * 1000 > checked)
                due = Math.min(due,w.resetsAt * 1000 + 1500);
        }
        if (dialog.open) for (const card of snapshot?.cards || []) {
            if (card.expiresAt) due = Math.min(due,card.expiresAt * 1000);
        }
        if (Number.isFinite(due)) timer = setTimeout(read, Math.min(due - now,2147483647));
    }
    function applySnapshot(next) {
        snapshot = next; checked = Date.now(); problem = '';
        if (noticeAccount !== undefined && noticeAccount !== next.accountId) notice = '';
        // A successful consumption can precede the backend's refreshed list.
        // Never turn that stale response into a second redemption.
        const auto = key(next.accountId,null);
        const previous = spent.get(auto);
        if (previous && next.availableCount !== null && next.availableCount < previous.count) spent.delete(auto);
        waiting = (next.availableCount > 0 && spent.has(auto) && (next.countOnly || previous.id === null)) ||
            next.cards.some(c => spent.has(key(next.accountId,c.id)));
        // At the reset boundary different servers can briefly disagree. Give
        // them time to converge without polling a closed panel indefinitely.
        if (!waiting && !next.windows.some(w => w.resetsAt && w.resetsAt * 1000 <= checked)) rechecks = 0;
        else if (rechecks < retryDelays.length)
            refreshDue = Math.min(refreshDue,checked + retryDelays[rechecks++]);
    }
    const fetchLimits = async () => CodexQuota.snapshot(await rpc('account/rateLimits/read',{}));
    async function read() {
        if (!connected || closed || submitting || reading) return;
        const generation = epoch;
        selection = null; reading = true; lastRead = Date.now(); refreshDue = Infinity;
        clearTimeout(timer);
        render();
        try {
            const next = await fetchLimits();
            if (generation !== epoch) return;
            applySnapshot(next);
        } catch (e) {
            if (generation !== epoch) return;
            problem = e.code === -32601 ? '远端 Codex 不支持查询额度，请更新远端 Codex。'
                : e.code === -32090 ? '远端返回的额度信息过大，请稍后刷新。'
                : '额度暂时无法读取，请确认远端已使用 ChatGPT 登录，或稍后刷新。';
            if (!e.rpcRejected && rechecks < retryDelays.length)
                refreshDue = Math.min(refreshDue, Date.now() + retryDelays[rechecks++]);
            snapshot = null; checked = 0;
        } finally {
            if (generation === epoch) { reading = false; render(); schedule(); }
        }
    }
    async function submit() {
        if (!selection || !connected || !dialog.open || submitting || reading || problem) return;
        const generation = epoch, opened = openings, original = snapshot, id = selection.id;
        if (!eligible(original,id)) { expired(); return; }
        submitting = true; selection = null; notice = '';
        noticeAccount = undefined;
        el('quotaBody').scrollTop = 0;
        clearTimeout(timer); render();
        let request;
        const operation = key(original.accountId,id);
        try {
            // Confirm against a fresh account, not a cached list from before a
            // workspace change. A count-only offer must still be count-only.
            const live = await fetchLimits();
            if (generation !== epoch) return;
            if (opened !== openings || !dialog.open || original.accountId !== live.accountId || !eligible(live,id) ||
                original.availableCount !== live.availableCount) {
                notice = '账号或卡状态已变化，或确认窗口已关闭。未提交，请重新核对。';
                return;
            }
            if (original.primary && live.primary?.remaining > original.primary.remaining && !attempts.has(operation)) {
                notice = '远端额度已恢复，未提交。请核对最新额度。';
                return;
            }
            // An explicit retry of an uncertain request reuses the original
            // idempotency key. Never enqueue another write on reconnect.
            noticeAccount = live.accountId;
            request = attempts.get(operation) || {account:live.accountId, id, count:live.availableCount, params:CodexQuota.redemption(id)};
            attempts.set(operation,request);
            const reply = await rpc('account/rateLimitResetCredit/consume',request.params);
            if (generation !== epoch) return;
            const result = CodexQuota.outcome(reply?.outcome);
            if (result) attempts.delete(operation);
            if (reply?.outcome === 'reset' || reply?.outcome === 'alreadyRedeemed') {
                spent.set(operation,request);
                // A subsequent count-only response may omit this card's ID.
                if (live.accountId) spent.set(key(live.accountId,null),request);
                rechecks = 0;
            }
            notice = result || uncertain;
        } catch (e) {
            if (generation !== epoch) return;
            if (request && e.code === -32601) attempts.delete(operation);
            notice = !request ? '无法核对重置卡，未提交。请刷新后重试。' :
                e.code === -32601 ? '远端 Codex 不支持使用重置卡，请先更新远端 Codex。' : uncertain;
        } finally {
            if (generation === epoch) {
                submitting = false;
                snapshot = null; checked = 0;
                el('quotaBody').scrollTop = 0;
                await read();
            }
        }
    }
    function reset() {
        ++epoch; clearTimeout(timer); refreshDue = Infinity;
        lastRead = rechecks = 0; waiting = false;
        notice = ''; noticeAccount = undefined;
        snapshot = selection = null; checked = 0;
        submitting = reading = false; problem = '';
        el('quotaBody').scrollTop = 0;
        render();
    }
    function back() {
        if (!dialog.open) return false;
        if (selection) { selection = null; render(); schedule(); refresh.focus(); }
        else { dialog.close(); schedule(); }
        return true;
    }
    toggle.onclick = () => {
        if (!connected || dialog.open) return;
        ++openings;
        closeHistoryOverlay();
        dialog.showModal(); render(); el('quotaBody').scrollTop = 0;
        if (Date.now() - checked > 15000) void read();
        else schedule();
    };
    el('quotaClose').onclick = () => { selection = null; back(); };
    el('quotaCancel').onclick = back;
    el('quotaSubmit').onclick = submit;
    dialog.oncancel = event => { event.preventDefault(); back(); };
    refresh.onclick = read;
    return {read, reset, back, updated, submitted:() => snapshot ? unresolved() : attempts.size > 0};
})();

function stopClient(note) {
    if (closed) return;
    clearTimeout(handshakeTimer);
    clearTimeout(detachedTimer);
    stopFollowing();
    flushItems();
    const quotaWarning = quota.submitted() ? '重置卡使用结果未确认，重连后请先核对额度和卡数。' : '';
    closed = true; connected = false; renderSpeed(true); quota.reset();
    disconnectImages();
    for (const item of pending.values()) { clearTimeout(item.timer); item.reject(new Error('连接已断开')); }
    pending.clear(); clearRequests(); controls();
    el('disconnect').disabled = true;
    el('compat').hidden = true;
    el('host').title = '';
    const progress = awaitingTurn || unconfirmed.size ? '发送结果待确认，请先查看历史对话，避免重复发送。'
        : startedTurn ? (privateStdio ? (window.RemoteCodex ? '本轮回复可能中断。' : '请保留 SSH 窗口和网络连接，稍后从历史对话核对进度。') : '请重新打开历史对话查看远端进度。') : '';
    status([note || 'Codex 会话已断开。', quotaWarning, progress].filter(Boolean).join(' '));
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
    if (CodexQuestions.close()) return true;
    if (quota.back()) return true;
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
enableImageGestures(el('original'));
el('preview').oncancel = e => { e.preventDefault(); closeImage(); };
el('scaleImage').onclick = () => imageScale(!el('original').classList.contains('actual'));
el('historyBackdrop').onclick = closeHistoryOverlay;
document.addEventListener('keydown', event => {
    if (!event.defaultPrevented && event.key === 'Escape' && panelBack()) event.preventDefault();
});
mobile.addEventListener('change', () => showHistory(!mobile.matches));
showHistory(!el('history').hidden);
let previewThread, dismissImagePreview;
function setHeading(thread) {
    if (previewThread && previewThread !== thread?.id) dismissImagePreview?.();
    previewThread = thread?.id;
    el('defaultModel').textContent = thread ? '跟随对话' : '远端默认';
    el('threadInfo').hidden = !thread;
    el('welcome').hidden = Boolean(thread);
    el('title').textContent = thread?.name || thread?.preview || '已有对话';
    el('project').textContent = thread?.cwd || '';
}
function canSwitch() {
    if (!connected || sending || joining !== null) return false;
    if (attachments.busy) { status('图片还在处理中，请稍后切换。'); return false; }
    // Keep unsent image bytes in memory only, with a bound across all threads.
    if (attachments.count) {
        let size = 0;
        for (const [id,draft] of drafts) {
            if (id !== (current?.id || '')) for (const f of draft.files || []) size += f.url.length;
        }
        for (const f of attachments.snapshot()) size += f.url.length;
        if (size > 8 * 1024 * 1024) {
            closeHistoryOverlay();
            status('图片草稿占用已达上限。请先发送或移除几张图片。'); return false;
        }
    }
    return true;
}
function resetTranscript() {
    ++historyRevision;
    historyHead = turnCursor = null;
    historyLimit = historyPageSize;
    historyWarnings.clear();
    resetImages();
    codeObserver?.disconnect();
    codeQueue.clear();
    completed.clear(); cancelAnimationFrame(paint); clearTimeout(paintDelay);
    paint = paintDelay = lastPaint = 0; queuedItems.clear(); queuedChars = 0;
    el('messages').replaceChildren(); rows.clear();
    el('jump').hidden = el('older').hidden = true;
}
function newView(thread, isArchived) {
    stopFollowing();
    resetTranscript();
    joining = null;
    clearRequests();
    if (resumed && current && !activeTurn && !unconfirmed.has(current.id) && !tasks.get(current.id)?.live) releaseThread(current.id);
    readFailed = false;
    writerConflict = false;
    const old = current?.id || '';
    if (old !== (thread?.id || '')) speed = '';
    drafts.delete(old);
    if (el('prompt').value || attachments.count || preferencesChanged || (!old && el('cwd').value)) {
        drafts.set(old,{text:el('prompt').value,files:attachments.snapshot(),cwd:el('cwd').value,model:el('model').value,effort:el('effort').value,changed:preferencesChanged});
    }
    ++view; current = thread; archived = isArchived; activeTurn = startedTurn = null; resumed = false;
    threadBusy = thread?.status?.type === 'active'; preferencesChanged = false;
    el('threadInfo').open = false; setHeading(thread);
    el('cwdRow').hidden = Boolean(thread);
    el('prompt').value = ''; el('cwd').value = '';
    for (const button of el('threads').children) {
        button.setAttribute('aria-current', String(button.dataset.id === thread?.id));
        button.updateNote();
    }
    if (mobile.matches) showHistory(false);
    // The composer owns the visible draft. Leaving a second copy here would
    // restore a submitted draft if a fork or new chat disconnects mid-send.
    const destination = thread?.id || '';
    const draft = drafts.get(destination);
    drafts.delete(destination);
    if (drafts.size > 30) drafts.delete(drafts.keys().next().value);
    attachments.restore(draft?.files);
    if (draft) {
        el('prompt').value = draft.text; el('cwd').value = draft.cwd;
    }
    if (draft?.changed) {
        preferencesChanged = true; el('model').value = draft.model;
        reasoning(draft.effort); renderSpeed();
    } else chooseDefaults();
    renderTasks(); observeDetached();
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
        const draft = drafts.get(t.id);
        note.textContent = unconfirmed.has(t.id) ? '待核对 · ' :
            tasks.has(t.id) ? taskLabel(tasks.get(t.id)) + ' · ' :
            current?.id !== t.id && (draft?.text || draft?.files?.length) ? '草稿 · ' :
            !isArchived && busy ? (waitsForInput(current?.id === t.id ? current : t) ? '待回答 · ' :
                waitsForApproval(current?.id === t.id ? current : t) ? '待确认 · ' : '进行中 · ') : '';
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
        if (sending || joining !== null) {
            closeHistoryOverlay();
            status('正在等待远端确认，请稍后切换。');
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
    renderMarkdown(body, source, current?.cwd || '');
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
    const {text, images} = itemContent(item, current?.id, turnId, current?.cwd);
    if (!images.length && !['userMessage','agentMessage'].includes(item.type)) {
        // A failed generation or updated tool result can retract a live image.
        const previous = rows.get(item.id);
        if (previous?.gallery && previous.imageTurn === turnId && previous.imageKind === item.type) {
            renderImages(previous,[]);
            previous.parentElement.remove();
            rows.delete(item.id);
        }
        return;
    }
    const body = message(item.id, item.type === 'userMessage' ? 'userMessage' : 'agentMessage', text, true, parent);
    if (images.length) { body.imageTurn = turnId; body.imageKind = item.type; }
    renderImages(body, images);
}
let omitItemsView = false;
async function turnPage(threadId, cursor, {stale = () => false, statusOnly = false, latest = false} = {}) {
    // Summary drops intermediate items, including generated images, tool
    // results and attachments in follow-up messages. Reserve it for status
    // checks and for a single turn that cannot fit in a wire message.
    let limit = latest || statusOnly ? 1 : historyLimit;
    let summary = statusOnly && deferredImages;
    const epoch = connectionEpoch;
    for (;;) {
        const params = {threadId, limit, sortDirection:'desc', cursor};
        if (!omitItemsView) params.itemsView = summary ? 'summary' : 'full';
        if (deferredImages) params.deferImages = true;
        try {
            const page = await rpc('thread/turns/list', params);
            if (params.itemsView === 'summary' && !statusOnly) {
                for (const turn of page.data || []) turn.imagesOmitted = true;
            }
            return page;
        } catch (e) {
            if (closed || epoch !== connectionEpoch || stale()) throw e;
            // Some older servers support paging but reject the view selector.
            // Keep the same cursor and negotiate deferred images independently.
            if (params.itemsView && [-32600,-32602].includes(e.code) &&
                /\bunknown field\s+['"`]?itemsView\b/i.test(errorText(e))) {
                omitItemsView = true;
                summary = false;
                continue;
            }
            if (params.deferImages && (e.code === -32602 || /deferImages|itemsView|unknown variant .summary/i.test(errorText(e)))) {
                deferredImages = false;
                if (statusOnly) summary = false;
                continue;
            }
            if (e.code !== -32090 || summary || statusOnly) throw e;
            // Some servers accept deferImages but inline the bytes anyway.
            // Keep the cursor and bound retries, including on subsequent pages.
            if (limit > 1) historyLimit = limit = 1;
            else if (params.itemsView) summary = true;
            else throw e;
        }
    }
}
function rememberFinished(id) {
    if (!id || completed.has(id)) return;
    completed.add(id);
    if (completed.size > 64) completed.delete(completed.values().next().value);
}
async function loadTurns(thread, earlier, generation, follow = false) {
    const box = el('transcript');
    const epoch = followEpoch, revision = historyRevision;
    const stale = () => closed || generation !== view || thread.id !== current?.id ||
        revision !== historyRevision || (follow && epoch !== followEpoch);
    if (!follow) el('older').disabled = true;
    try {
        let turns, cursor = null, replaceHistory = false;
        try {
            if (!fullHistoryOnly) {
                const page = await turnPage(thread.id, earlier ? turnCursor : null,
                    {stale, latest:follow && Boolean(historyHead)});
                if (stale()) return;
                turns = (page.data || []).slice().reverse(); cursor = page.nextCursor;
                // Other Codex clients can finish many turns while this panel is
                // offline. Join at the newest known turn, not at a page boundary.
                if (follow && historyHead && cursor && turns.length && !turns.some(t => t.id === historyHead)) {
                    const seen = new Set();
                    let before = cursor;
                    while (before && seen.size < 3 && !seen.has(before)) {
                        seen.add(before);
                        const older = await turnPage(thread.id,before,{stale});
                        if (stale()) return;
                        const data = older.data || [];
                        const overlap = data.findIndex(t => t.id === historyHead);
                        turns = data.slice(0,overlap < 0 ? data.length : overlap + 1).reverse().concat(turns);
                        if (overlap >= 0) break;
                        before = older.nextCursor;
                    }
                    // Bound the catch-up cost. If the anchor has disappeared or
                    // is much older, restore a contiguous window with pagination.
                    if (turns[0]?.id !== historyHead) {
                        replaceHistory = true;
                        cursor = before;
                    }
                }
            }
        } catch (e) {
            if (/not materialized/i.test(errorText(e))) turns = [];
            else if (e.code === -32601 || /method not found|unknown (method|variant)|thread\/turns\/list.*requires experimentalApi/i.test(errorText(e))) fullHistoryOnly = true;
            else throw e;
        }
        if (!turns) turns = (await rpc('thread/read', {threadId:thread.id, includeTurns:true})).thread.turns || [];
        if (stale()) return;
        if (replaceHistory) resetTranscript();
        if (!earlier && turns.length) historyHead = turns[turns.length - 1].id;
        const initialHeight = box.scrollHeight, initialTop = box.scrollTop, pinned = atLatest(box);
        const fragment = document.createDocumentFragment();
        for (const turn of turns) {
            const warning = historyWarnings.get(turn.id);
            if (turn.imagesOmitted && !warning) {
                const note = document.createElement('small');
                note.textContent = '本轮内容过大，仅显示摘要。请在原应用中查看完整图片。';
                fragment.append(note);
                historyWarnings.set(turn.id,note);
            } else if (!turn.imagesOmitted && warning) {
                warning.remove();
                historyWarnings.delete(turn.id);
            }
            // Notifications can trail a history read. They must not confirm
            // an unrelated pending send, even if its own response is lost.
            if (!earlier && ['completed','failed','interrupted'].includes(turn.status))
                rememberFinished(turn.id);
            for (const item of turn.items || []) renderItem(item, fragment, turn.id);
        }
        if (earlier) el('messages').prepend(fragment); else el('messages').append(fragment);
        // History may report completion before the server resolves the request.
        // A newer turn can already be running in the same conversation.
        if (!earlier) for (const card of Array.from(el('approvals').children)) {
            const request = card.request;
            if (!completed.has(request?.params?.turnId || card.asyncTurnId)) continue;
            if (request) {
                retireRequest(request);
                tasks.get(thread.id)?.approvals.delete(request.id);
            }
            removeRequest(card);
        }
        if (!earlier && !archived && thread.status?.type === 'active') {
            const last = turns[turns.length-1];
            // Only the most recent unanswered prompt of a still-active turn
            // may accept a steer. History and finished turns stay read-only.
            if (last?.status === 'inProgress') {
                const latest = [...(last.items || [])].reverse().find(i => i.type === 'userMessage' || isAsyncQuestion(i));
                if (isAsyncQuestion(latest)) showAsyncQuestion(latest,last.id);
                else if (latest && asyncCard()) removeRequest(asyncCard());
            }
        }
        // Polling the newest page must not reset older history pagination.
        if (!follow || replaceHistory) { turnCursor = cursor; el('older').hidden = !cursor; }
        if (earlier) box.scrollTop = initialTop + box.scrollHeight - initialHeight;
        else if (!follow || pinned) box.scrollTop = box.scrollHeight;
        updateJump();
        if (!earlier) return turns[turns.length - 1];
    } finally { if (!follow && generation === view) el('older').disabled = closed; }
}
// A live request can arrive between an idle thread/read and a newer turn
// page. History alone can retain inProgress after a client has exited.
function hasLiveRequest(turn) {
    return turn?.status === 'inProgress' && Boolean(turn.id) &&
        Array.from(el('approvals').children).some(card => card.request?.params?.turnId === turn.id);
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
async function openThread(t, isArchived, recovering = false) {
    if (closed || !connected || sending || joining !== null) return;
    const same = current?.id === t.id && archived === isArchived;
    if (same && activeTurn) { closeHistoryOverlay(); return; }
    if (same && loading) return;
    if (!same && !canSwitch()) return;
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
            if (hasLiveRequest(last)) threadBusy = true;
            const checked = !recovering && unconfirmed.delete(thread.id);
            if (checked && !threadBusy) releaseThread(thread.id);
            const task = tasks.get(thread.id);
            if (task) restoreTask(task,last);
            if (!threadBusy) {
                clearRequests();
                if (resumed) releaseThread(thread.id);
            }
            const terminal = task?.done && task.turnId === last?.id && last.status === 'inProgress'
                ? {status:task.done} : last;
            updateCurrentNote();
            status(isArchived ? '已归档 · 可查看历史' :
                unconfirmed.has(thread.id) ? '已恢复连接。请先核对发送结果。' :
                hasQuestion() ? observingStatus() : task?.approvals.size ? '远端正在等待操作确认。' :
                activeTurn ? replyStatus() : threadBusy ? observingStatus() :
                checked ? '已刷新。请核对最后一条消息，再决定是否重发。' : lastTurnStatus(terminal));
            if (threadBusy && !isArchived && !activeTurn) followThread(thread.id, generation);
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
    if (asyncCard()) return 'Codex 正在运行，可补充回答。';
    if (hasQuestion()) return 'Codex 正在等你回答。';
    if (flags.includes('waitingOnUserInput')) return resumed ? '尚未收到原问题，可再次查看，或在原 Codex 窗口回答。' : 'Codex 有问题等你回答。';
    if (flags.includes('waitingOnApproval') || el('approvals').children.length) return '远端正在等待操作确认。';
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
            threadBusy = Boolean(activeTurn) || thread.status?.type === 'active' || hasLiveRequest(last);
            const task = tasks.get(id);
            if (task && !task.live) {
                task.thread = current;
                task.observed = threadBusy && last?.id === task.turnId && last.status === 'inProgress';
            }
            updateCurrentNote();
            if (!threadBusy) {
                finishTask(tasks.get(id),last?.status);
                syncPreferences(thread);
                clearRequests();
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
            finishTask(tasks.get(thread.id),last?.status);
            syncPreferences(read.thread);
            status(lastTurnStatus(last));
        }
    } catch (e) { if (epoch === followEpoch) status('刷新对话失败 · ' + errorText(e)); }
}
function releaseThread(threadId) {
    const releasing = rpc('thread/unsubscribe',{threadId}).catch(() => {});
    if (current?.id === threadId) {
        resumed = false;
        release = releasing;
    }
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
    const epoch = connectionEpoch;
    try { return await attachThread('thread/resume', params); }
    catch (error) {
        if (!writerBusy(error)) throw error;
        // Another panel may have just unsubscribed. Only retry acquiring the thread, never a submitted turn.
        await new Promise(resolve => setTimeout(resolve, 1500));
        if (closed || epoch !== connectionEpoch) throw error;
        return attachThread('thread/resume', params);
    }
}
async function replaceForkHistory(thread, generation) {
    // A branch has its own cursors and image keys. Never read an inherited
    // lazy card using the parent thread's reference, even during rollback.
    resetTranscript();
    try { await loadTurns(thread, false, generation); }
    catch {
        if (!closed && generation === view && current?.id === thread.id) {
            const note = document.createElement('small');
            note.textContent = '暂时无法读取历史。请稍后重新打开这条对话。';
            el('messages').append(note);
        }
    }
}
async function sendTurn(fork = false) {
    const input = el('prompt').value;
    if (attachments.busy || (!input.trim() && !attachments.count) ||
        (fork ? el('fork').disabled || el('fork').hidden : el('send').disabled)) return;
    const files = attachments.snapshot();
    const modalities = models.get(el('model').value)?.inputModalities;
    if (files.length && Array.isArray(modalities) && modalities.length && !modalities.includes('image')) {
        status('当前模型不支持图片，请切换模型或移除图片。'); return;
    }
    const source = current, generation = view, conflict = writerConflict;
    const reloadHistory = fork && (rows.size > 0 || turnCursor || historyHead || queuedItems.size > 0);
    sending = true; controls();
    try {
        await release;
        if (closed || generation !== view) return;
        if (!resumed || fork) {
            if (current && !fork) {
                const read = await rpc('thread/read',{threadId:current.id,includeTurns:false});
                if (closed || generation !== view) return;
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
                clearRequests();
                renderSpeed(true);
            }
            current = result.thread; resumed = true; writerConflict = false; threadBusy = false;
            setHeading(current); el('cwdRow').hidden = true;
            if (reloadHistory) {
                status('正在载入新分支的历史…');
                await replaceForkHistory(current, generation);
                if (closed || generation !== view || current !== result.thread) return;
            }
        }
        stopFollowing();
        const params = {threadId:current.id, input:attachments.input(input,files)};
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
            // DOMException.code (e.g. AbortError = 20) is not a server rejection.
            if (e.rpcRejected || (Number.isInteger(e.code) && e.code < 0) || [400,413].includes(e.httpStatus)) {
                if (!source || fork) {
                    releaseThread(current.id);
                    current = source; writerConflict = conflict;
                    setHeading(source); el('cwdRow').hidden = Boolean(source);
                    threadBusy = source?.status?.type === 'active';
                    if (reloadHistory) {
                        await replaceForkHistory(source, generation);
                        if (closed || generation !== view || current !== source) return;
                    }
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
        attachments.clear();
        if (!current.preview) current.preview = input.slice(0,100) || files.length + ' 张图片';
        setHeading(current);
        if (result.turn && result.turn.status === 'inProgress' && !completed.has(result.turn.id)) {
            activeTurn = startedTurn = result.turn.id; threadBusy = true;
            trackTurn(current,startedTurn);
            status(replyStatus());
        } else if (result.turn && resumed && !activeTurn) {
            releaseThread(current.id);
        }
        rememberCurrent();
    } catch (e) {
        if (!closed && generation === view) {
            if (current && writerBusy(e)) {
                writerConflict = true; status('另一个 Codex 客户端正持有原对话。可在新分支中发送，或等原客户端释放后重试。');
            } else status(errorText(e));
        }
    }
    finally {
        if (generation === view) {
            awaitingTurn = false; observedTurn = null; sending = false; controls();
        }
    }
}
const resolvedRequests = new Set();
const requestKey = msg => JSON.stringify([msg.params?.threadId,msg.params?.turnId,msg.id]);
function retireRequest(msg) {
    resolvedRequests.add(requestKey(msg));
    if (resolvedRequests.size > 256) resolvedRequests.delete(resolvedRequests.values().next().value);
}
function removeRequest(card) {
    CodexQuestions.close(card);
    card.remove();
}
// Async agent messages have no server request ID. Steer only the turn that
// produced this message, never start a new turn to deliver a late answer.
function showAsyncQuestion(item, turnId) {
    if (!current || archived || !turnId || !item.id || completed.has(turnId) ||
        (activeTurn && activeTurn !== turnId) || waitsForInput(current) || waitsForApproval(current)) return;
    const threadId = current.id, epoch = connectionEpoch, generation = view;
    const key = JSON.stringify([threadId,turnId,item.id]), previous = asyncCard();
    if (answeredAsync.has(key) || previous?.asyncKey === key || (!previous && hasQuestion())) return;
    const questions = CodexQuestions.parse(item.questions?.length ? item.questions :
        [{title:item.text?.slice(0,16384) || '给正在运行的 Codex 补充信息'}],true);
    if (!questions) return;
    if (previous) removeRequest(previous);
    const task = tasks.get(threadId);
    if (task?.turnId === turnId) task.asyncItem = item;
    const sameView = () => generation === view && epoch === connectionEpoch && current?.id === threadId && connected && !closed;
    const valid = () => sameView() && threadBusy && !completed.has(turnId) && card.isConnected &&
        (activeTurn || historyHead) === turnId && !waitsForInput(current) && !waitsForApproval(current);
    const card = CodexQuestions.create(item,questions,async text => {
        if (!valid() || joining !== null || answeredAsync.has(key)) return;
        joining = threadId; controls();
        try {
            if (!resumed) {
                await attachThread('thread/resume',{threadId,excludeTurns:true});
                if (!sameView() || !threadBusy) {
                    if (epoch === connectionEpoch && !closed && (current?.id !== threadId || !threadBusy)) releaseThread(threadId);
                    return;
                }
                resumed = true;
            }
            if (!valid()) return;
            answeredAsync.add(key);
            if (answeredAsync.size > 128) answeredAsync.delete(answeredAsync.values().next().value);
            if (task?.asyncItem?.id === item.id) task.asyncItem = null;
            removeRequest(card);
            status('正在补充回答…');
            await rpc('turn/steer',{threadId,expectedTurnId:turnId,input:[{type:'text',text,text_elements:[]}]});
            if (sameView() && threadBusy && !hasQuestion()) status('补充回答已发送。');
        } catch (e) {
            if (sameView()) status('未能确认补充回答，不会自动重发。' + errorText(e));
        } finally {
            if (sameView()) { joining = null; controls(); }
        }
    });
    card.dataset.question = 'async';
    card.asyncKey = key;
    card.asyncTurnId = turnId;
    el('approvals').append(card);
    status('Codex 正在运行，可补充回答。');
    controls();
}
function showQuestion(msg, questions) {
    const {threadId,turnId} = msg.params, epoch = connectionEpoch;
    if (asyncCard()) {
        const task = tasks.get(threadId);
        if (task) task.asyncItem = null;
        removeRequest(asyncCard());
    }
    const card = CodexQuestions.create(msg, questions, async answers => {
        const task = tasks.get(threadId);
        if (epoch !== connectionEpoch || closed || !connected || !card.isConnected ||
            current?.id !== threadId || !(resumed || joining === threadId) ||
            (turnId && (completed.has(turnId) || (activeTurn && turnId !== activeTurn))) ||
            resolvedRequests.has(requestKey(msg)) || (task && task.approvals.get(msg.id) !== msg)) return;
        retireRequest(msg);
        task?.approvals.delete(msg.id);
        removeRequest(card);
        renderTasks(); controls();
        status('正在提交回答…');
        try {
            // A tool question is a server request, not a new chat message.
            // Keep the original JSON-RPC id (including numeric zero).
            await transport({id:msg.id,result:{answers}});
            if (epoch === connectionEpoch && current?.id === threadId && connected && threadBusy && !hasQuestion())
                status('回答已发送，等待 Codex 继续。');
        } catch {
            if (epoch === connectionEpoch && current?.id === threadId && connected)
                status('回答的发送结果未确认，请核对远端进度。不会自动重发。');
        }
    });
    card.dataset.request = JSON.stringify(msg.id);
    card.dataset.question = 'blocking';
    card.request = msg;
    el('approvals').append(card);
    el('compose').scrollTop = 0;
    status('Codex 正在等你回答。');
    controls();
    if (openingQuestion?.id === threadId && openingQuestion.view === view) {
        const open = openingQuestion;
        openingQuestion = null;
        if (Date.now() - open.time < 10000 && !el('quotaPanel').open && !el('preview').open && !el('filePreview').open)
            card.openQuestions();
    }
}
function serverRequest(msg) {
    const p = msg.params || {}, method = msg.method;
    if ((!Number.isSafeInteger(msg.id) && typeof msg.id !== 'string') || resolvedRequests.has(requestKey(msg))) return;
    const task = tasks.get(p.threadId);
    const attached = current && p.threadId === current.id && (resumed || joining === current.id);
    if (attached && ((p.turnId && (completed.has(p.turnId) || (activeTurn && activeTurn !== p.turnId))) ||
        Array.from(el('approvals').children).some(card => card.dataset.request === JSON.stringify(msg.id)))) return;
    if (task) {
        if (task.done || (p.turnId && task.turnId !== p.turnId)) return;
        // A history poll is read-only. Only a fresh request on the current
        // connection after explicit rejoining can be answered for a detached turn.
        if (!task.live && !(attached && task.observed && p.turnId === task.turnId)) return;
        if (task.approvals.has(msg.id) && task.approvals.get(msg.id) !== msg) return;
        if (!task.approvals.has(msg.id)) {
            task.approvals.set(msg.id,msg); renderTasks();
        }
    }
    if (!attached) return;
    if (isQuestion(msg)) {
        const questions = CodexQuestions.parse(p.questions);
        if (!questions) { status('无法读取完整问题，请在原 Codex 窗口回答。'); return; }
        showQuestion(msg,questions);
    } else if (method === 'item/commandExecution/requestApproval' || method === 'item/fileChange/requestApproval') {
        const network = p.networkApprovalContext;
        const detail = [network && ('目标主机  ' + (network.host || '未提供') + '\n协议  ' + (network.protocol || '未提供')),
            p.command, p.cwd, p.grantRoot, p.reason, p.additionalPermissions &&
            '附加权限\n' + JSON.stringify(p.additionalPermissions,null,2)].filter(v => typeof v === 'string').join('\n');
        const card = document.createElement('section'), question = document.createElement('strong'), context = document.createElement('pre');
        question.textContent = network ? '允许远端访问以下网络地址？' :
            method.includes('commandExecution') ? '允许远端执行本次命令？' : '允许远端执行本次文件修改？';
        context.textContent = detail || '远端未提供更多说明。';
        card.append(question, context); card.dataset.request = JSON.stringify(msg.id); card.request = msg;
        const choices = Array.isArray(p.availableDecisions) ? p.availableDecisions : ['decline','accept'];
        const epoch = connectionEpoch;
        let answered = false;
        for (const [label,decision] of [['拒绝','decline'],['允许这一次','accept'],['取消本轮','cancel']]) {
            if (!choices.includes(decision)) continue;
            const choice = document.createElement('button'); choice.type = 'button'; choice.textContent = label;
            choice.onclick = async () => {
                if (answered || epoch !== connectionEpoch || closed || !connected || !card.isConnected ||
                    current?.id !== p.threadId || (!resumed && joining !== p.threadId)) return;
                if (task && task.approvals.get(msg.id) !== msg) return;
                answered = true;
                retireRequest(msg);
                task?.approvals.delete(msg.id);
                card.remove();
                try { await transport({id:msg.id, result:{decision}}); }
                catch (e) { if (!closed && connected && epoch === connectionEpoch && current?.id === p.threadId)
                    status('审批结果未确认，请在远端核对。' + errorText(e)); }
            };
            card.append(choice);
        }
        if (card.children.length === 2) context.textContent += '\n请在原 Codex 窗口处理此请求。';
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
        if (msg.error) { const e = new Error(msg.error.message || '远端请求失败'); e.code = msg.error.code; e.rpcRejected = true; wait.reject(e); }
        else wait.resolve(msg.result); return;
    }
    const p = msg.params || {};
    if (msg.method === 'account/rateLimits/updated') { quota.updated(); return; }
    if (msg.method === 'account/updated') { quota.reset(); void quota.read(); return; }
    if (msg.method === 'serverRequest/resolved') {
        for (const task of tasks.values()) {
            const msg = task.approvals.get(p.requestId);
            if (msg && (!p.threadId || p.threadId === task.thread.id)) {
                retireRequest(msg);
                task.approvals.delete(p.requestId);
                renderTasks();
            }
        }
        if (p.threadId && p.threadId !== current?.id) return;
        for (const card of Array.from(el('approvals').children)) {
            if (card.dataset.request !== JSON.stringify(p.requestId)) continue;
            if (card.request) retireRequest(card.request);
            removeRequest(card);
        }
        controls();
        return;
    }
    const task = tasks.get(p.threadId);
    if (task) {
        cacheOutput(task,msg.method,p);
        if (p.threadId !== current?.id || loading) {
            backgroundEvent(task,msg.method,p);
            return;
        }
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
        if (msg.method === 'item/completed') {
            if (isAsyncQuestion(p.item)) showAsyncQuestion(p.item,p.turnId);
            else if (p.item?.type === 'userMessage' && asyncCard()) {
                if (task?.turnId === p.turnId) task.asyncItem = null;
                removeRequest(asyncCard());
            }
        }
        if (pinned) box.scrollTop = box.scrollHeight;
        updateJump();
        return;
    }
    if (msg.method === 'turn/started') {
        if (completed.has(p.turn.id)) return;
        if (activeTurn && activeTurn !== p.turn.id) clearRequests();
        if (awaitingTurn) {
            observedTurn = p.turn;
            trackTurn(current,p.turn.id);
        }
        activeTurn = p.turn.id; threadBusy = true; status(replyStatus());
    }
    else if (msg.method === 'turn/completed') {
        if (completed.has(p.turn.id) || (activeTurn && activeTurn !== p.turn.id)) return;
        if (awaitingTurn && observedTurn?.id === p.turn.id) observedTurn = p.turn;
        rememberFinished(p.turn.id);
        if (!awaitingTurn || observedTurn?.id === p.turn.id) historyHead = p.turn.id;
        activeTurn = startedTurn = null; threadBusy = false;
        stopFollowing();
        flushItems();
        const box = el('transcript'), pinned = atLatest(box);
        for (const item of p.turn.items || []) renderItem(item, el('messages'), p.turn.id);
        if (pinned) box.scrollTop = box.scrollHeight;
        updateJump();
        clearRequests();
        if (task?.turnId === p.turn.id) finishTask(task,p.turn.status);
        if (resumed && !awaitingTurn) releaseThread(p.threadId);
        status(p.turn.status === 'interrupted' ? '已停止生成' : lastTurnStatus(p.turn));
    } else if (msg.method === 'thread/status/changed') {
        current.status = p.status;
        if ((waitsForInput(current) || waitsForApproval(current)) && asyncCard()) {
            if (task) task.asyncItem = null;
            removeRequest(asyncCard());
        }
        const wasBusy = threadBusy;
        threadBusy = Boolean(activeTurn) || p.status?.type === 'active';
        if (!resumed && !loading && !sending && !archived && threadBusy) {
            status(observingStatus());
            if (!wasBusy) followThread(current.id, view);
        }
        if (!archived && !threadBusy && wasBusy && !loading && !sending) {
            clearRequests();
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
function beginReconnect(attempt, maxAttempts) {
    if (closed) return;
    clearTimeout(handshakeTimer);
    // Invalidate every callback from the old socket, including delayed
    // writer retries. Keep the mounted history, viewport and unsent files.
    ++connectionEpoch; ++directory; ++view;
    resolvedRequests.clear();
    stopFollowing(); clearTimeout(detachedTimer);
    flushItems(); disconnectImages();
    if (awaitingTurn && current) {
        if (!observedTurn) unconfirmed.set(current.id,current);
        else { el('prompt').value = ''; attachments.clear(); }
    }
    for (const task of tasks.values()) {
        if (task.done) continue;
        task.approvals.clear(); task.asyncItem = null; task.live = false; task.check = true;
    }
    for (const item of pending.values()) { clearTimeout(item.timer); item.reject(Error('连接已中断')); }
    pending.clear();
    activeTurn = startedTurn = observedTurn = joining = null;
    release = Promise.resolve();
    reconnecting = true;
    interrupts.clear();
    connected = loading = sending = awaitingTurn = resumed = false;
    quota.reset();
    clearRequests();
    for (const id of ['refresh','archived','older','moreThreads']) el(id).disabled = true;
    for (const button of el('threads').children) button.disabled = true;
    el('compat').textContent = '正在重连';
    status('连接中断，正在重连（' + attempt + '/' + maxAttempts + '）…');
    renderTasks(); controls();
}
async function restoreConnection(epoch) {
    if (closed || epoch !== connectionEpoch) return;
    reconnecting = false;
    for (const id of ['refresh','archived','older','moreThreads']) el(id).disabled = false;
    for (const button of el('threads').children) button.disabled = false;
    resumeImages();
    renderTasks();
    const t = current;
    status('已重新连接。');
    const reading = t ? openThread(t,archived,true) : Promise.resolve();
    observeDetached();
    await Promise.all([reading,listThreads()]);
    if (closed || epoch !== connectionEpoch) return;
    if (!models.size) await getModels().catch(() => {});
    controls();
}
async function initialize(label) {
    const epoch = connectionEpoch;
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
        if (closed || epoch !== connectionEpoch) return;
        await transport({method:'initialized',params:{}});
        if (closed || epoch !== connectionEpoch) return;
        connected = initializedOnce = true; el('compat').hidden = false;
        void quota.read();
        if (reconnecting) { await restoreConnection(epoch); return; }
        status(privateStdio ? el('host').title : '已连接 · 选择历史对话或开始新对话'); controls();
        await Promise.all([listThreads(), getModels().catch(e => { if (!closed) status('模型列表暂不可用，可用远端默认模型。'+errorText(e)); })]);
    } catch (e) {
        if (epoch === connectionEpoch && !closed) {
            stopClient('无法连接远端 Codex · '+errorText(e));
            void closeTransport?.();
        }
    }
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
    if (el('newChat').disabled || !canSwitch()) return;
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
    const id = current.id, generation = view, epoch = connectionEpoch;
    if (waitsForInput(current)) openingQuestion = {id,view,time:Date.now()};
    joining = id; controls();
    try {
        await attachThread('thread/resume',{threadId:id,excludeTurns:true});
        if (generation === view && epoch === connectionEpoch && !closed) {
            if (threadBusy) { resumed = true; status(observingStatus()); }
            else releaseThread(id);
        }
        else if (epoch === connectionEpoch && current?.id !== id && !closed) await rpc('thread/unsubscribe',{threadId:id});
    } catch (e) {
        if (!closed && generation === view) {
            clearRequests();
            tasks.get(id)?.approvals.clear();
            status('无法接入本轮对话，请在原 Codex 窗口处理。'+errorText(e));
        }
    }
    finally { if (generation === view) { joining = null; controls(); } }
};
el('stop').onclick = async () => {
    const turnId = stoppableTurn();
    if (!current || !turnId || el('stop').disabled) return;
    const threadId = current.id, epoch = connectionEpoch;
    interrupts.set(threadId,turnId); controls(); status('正在停止生成…');
    try { await rpc('turn/interrupt',{threadId,turnId}); }
    catch(e) {
        if (!closed && epoch === connectionEpoch && current?.id === threadId && stoppableTurn() === turnId)
            status(errorText(e));
    } finally {
        if (epoch === connectionEpoch && interrupts.get(threadId) === turnId) {
            interrupts.delete(threadId); controls();
        }
    }
};
el('disconnect').onclick = async () => {
    const warning = leaveWarning();
    if (warning && !confirm(warning)) return;
    stopClient('已断开。');
    try { await closeTransport(); } catch { /* The SSH transport may already have closed. */ }
};
attachments.init();
status('正在连接远端 Codex…');
window.codexClosed = stopClient;
let wire, handshakeTimer;
function connectWire(label, accept, pong) {
    const epoch = connectionEpoch;
    clearTimeout(handshakeTimer);
    const channel = new CodexWire(accept, (stdio, drain) => {
        if (closed || wire !== channel || epoch !== connectionEpoch) return;
        clearTimeout(handshakeTimer);
        remoteDrain = Boolean(drain);
        privateStdio = stdio && !remoteDrain;
        void initialize(label);
    }, receive, data => {
        Promise.resolve().then(() => !closed && epoch === connectionEpoch && pong(data)).catch(() => {
            if (epoch === connectionEpoch && !closed) status('连接不稳定，正在等待远端响应…');
        });
    }, () => {
        stopClient('已离开远端 Codex 后台服务');
        void closeTransport?.();
    }, id => {
        const request = pending.get(id);
        if (request?.method === 'account/rateLimits/read') {
            receive({id,error:{code:-32090,message:'远端返回的额度信息过大。'}});
            return true;
        }
        if (!['thread/images/read','thread/turns/list','thread/read'].includes(request?.method)) return false;
        receive({id,error:{code:-32090,message:'远端返回的图片或对话过大，请在原应用中查看。'}});
        return true;
    });
    wire = channel;
    // HTTP long polls can keep succeeding while SSH is waiting for a login
    // or a broken CLI never writes its first byte. Never time out a live turn.
    handshakeTimer = setTimeout(() => {
        if (closed || wire !== channel || epoch !== connectionEpoch || channel.open) return;
        stopClient('Codex 启动超时。请检查 SSH 登录提示和远端 Codex 版本，然后重新连接。');
        void closeTransport?.();
    }, initializedOnce ? 45000 : 120000);
}
if (window.RemoteCodex) {
    let session = '', lastChunk = -1;
    if (typeof window.RemoteCodex.dismissImagePreview === 'function') {
        dismissImagePreview = () => { if (session) window.RemoteCodex.dismissImagePreview(session); };
    }
    if (typeof window.RemoteCodex.previewImageFile === 'function') {
        requestImagePreview = path => {
            if (session) window.RemoteCodex.previewImageFile(path,session);
        };
    }
    window.codexBack = panelBack;
    transport = msg => { if (!window.RemoteCodex.send(JSON.stringify(msg),session)) throw new Error('SSH 未就绪或发送队列已满。'); };
    closeTransport = () => window.RemoteCodex.close();
    window.codexReconnecting = (attempt,limit) => { session = ''; beginReconnect(attempt,limit); };
    window.codexConnected = (label,accept) => {
        if (closed) return;
        session = accept; lastChunk = -1;
        connectWire(label,accept,data => {
            if (!window.RemoteCodex.pong(data,accept)) throw new Error('无法发送 Codex 心跳。');
        });
    };
    window.codexOutput = (base64, sequence, accept) => {
        if (closed || !session || session !== accept) return;
        try {
            if (sequence <= lastChunk) return;
            if (lastChunk >= 0 && sequence !== lastChunk + 1) throw new Error('Codex 消息接收不完整，请重新连接。');
            lastChunk = sequence;
            wire.push(base64);
        } catch (e) { stopClient(errorText(e)); window.RemoteCodex.close(); }
        finally { window.RemoteCodex.ack(sequence,accept); }
    };
    window.RemoteCodex.ready();
} else {
    const token = location.hash.slice(1);
    let session = '';
    const post = async (name, data, abort = new AbortController()) => {
        const headers = {Authorization:'Bearer '+token,'Content-Type':'application/json'};
        if (session && ['send','pong','events','image-preview'].includes(name)) headers['X-RemoteDesk-Session'] = session;
        const timeout = setTimeout(() => abort.abort(),name === 'events' ? 35000 : 45000);
        try {
            const response = await fetch('/api/'+name,{method:'POST',cache:'no-store',credentials:'omit',keepalive:name === 'close',
                signal:abort.signal,headers,body:JSON.stringify(data)});
            if (!response.ok) {
                const detail = await response.json().catch(() => ({}));
                const error = new Error(detail.error || (response.status === 409 ? '面板连接已变更。请返回原标签页，或从 RemoteDesk 重新打开。' :
                    response.status === 410 ? 'SSH 已结束。请核对目标系统、SSH 登录和 Codex 安装。' : '本机面板请求失败（HTTP '+response.status+'）'));
                error.httpStatus = response.status;
                throw error;
            }
            return name === 'image-preview' ? await response.blob() : await response.json();
        } finally { clearTimeout(timeout); }
    };
    requestImagePreview = path => {
        if (session && connected) confirmFilePreview(path,(file,abort) => post('image-preview',{path:file},abort));
    };
    transport = msg => post('send',msg);
    closeTransport = () => post('close',{}).catch(() => {});
    const delay = ms => new Promise(resolve => setTimeout(resolve,ms));
    // Only retry reads with the same sequence. The local bridge holds the last
    // batch until the next sequence is requested. Never retry writes here.
    async function readBatch(sequence) {
        for (let i=0; !closed; i++) {
            try { return await post('events',{sequence}); }
            catch (e) {
                if (i >= 3 || (e.httpStatus && e.httpStatus !== 503)) throw e;
                await delay([400,1200,3000][i]);
            }
        }
    }
    const waits = [1000,3000,8000,15000];
    let attempt = 0, connectedSince = 0;
    async function reopen() {
        if (connectedSince && Date.now() - connectedSince > 30000 && connected) attempt = 0;
        while (attempt < waits.length) {
            beginReconnect(++attempt,waits.length);
            await delay(waits[attempt-1]);
            if (closed) return;
            try { return await post('reconnect',{accept:session}); }
            catch (e) {
                if (e.httpStatus && e.httpStatus !== 503) throw e;
            }
        }
        throw Error('重连未成功。请重新打开 Codex 面板，核对历史对话。');
    }
    (async () => {
        try {
            let info = await post('open',{});
            window.addEventListener('beforeunload', e => {
                if (leaveWarning()) { e.preventDefault(); e.returnValue = true; }
            });
            window.addEventListener('pagehide', e => {
                if (!e.persisted && !closed) { stopClient('已离开面板。'); void closeTransport(); }
            });
            while (!closed && info) {
                session = info.accept;
                connectedSince = Date.now();
                connectWire(info.label,session,data => post('pong',data));
                for (let seq=0; !closed; ++seq) {
                    const batch = await readBatch(seq);
                    if (closed) return;
                    for (const bytes of batch.wire || []) wire.push(bytes);
                    if (closed) return;
                    if (!batch.closed) continue;
                    if (!initializedOnce || !batch.retryable) { stopClient(batch.error); return; }
                    // Let acknowledgements in the final batch settle first.
                    await Promise.resolve();
                    info = await reopen();
                    break;
                }
            }
        } catch (e) {
            stopClient(errorText(e));
            if (wire) void closeTransport();
        }
    })();
}
