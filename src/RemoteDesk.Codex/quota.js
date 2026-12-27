'use strict';

// Only consume full account/rateLimits/read replies. The rolling event is
// sparse and cannot tell us whether the account still has a reset credit.
const CodexQuota = (() => {
    function text(value, limit) {
        return typeof value === 'string'
            ? value.slice(0, limit).replace(/[\u0000-\u001f\u007f-\u009f\u202a-\u202e\u2066-\u2069]/g, ' ').trim()
            : '';
    }

    // Opaque IDs may be rejected but must never be shortened or rewritten.
    function validId(id) {
        return typeof id === 'string' && id.length <= 512 && id.trim() !== '' &&
            !/[\u0000-\u001f\u007f-\u009f\ud800-\udfff]/u.test(id);
    }

    function timestamp(seconds) {
        return Number.isSafeInteger(seconds) && seconds > 0 && seconds <= 253402300799 ? seconds : null;
    }

    function period(minutes, fallback) {
        if (!Number.isSafeInteger(minutes) || minutes <= 0) return fallback;
        if (minutes === 10080) return '每周';
        if (minutes === 1440) return '每天';
        if (minutes % 1440 === 0) return minutes / 1440 + ' 天';
        if (minutes % 60 === 0) return minutes / 60 + ' 小时';
        return minutes + ' 分钟';
    }

    function snapshot(result, nowMs = Date.now()) {
        const windows = [], cards = [];
        const meters = result?.rateLimitsByLimitId;
        const main = result?.rateLimits ?? meters?.codex;
        const mainId = typeof main?.limitId === 'string' && main.limitId || 'codex';
        const mirror = meters && Object.prototype.hasOwnProperty.call(meters, mainId) ? meters[mainId] : null;
        const seen = new Set([mainId]);
        function add(bucket, prefix, fallback) {
            for (const field of ['primary', 'secondary']) {
                const window = bucket?.[field] ?? fallback?.[field];
                const used = window?.usedPercent;
                if (!Number.isSafeInteger(used) || used < 0 || windows.length >= 12) continue;
                const name = period(window.windowDurationMins, field === 'primary' ? '主额度' : '次额度');
                windows.push({name:prefix + name, remaining:Math.max(0, 100 - used), resetsAt:timestamp(window.resetsAt)});
            }
            const individual = bucket?.individualLimit ?? fallback?.individualLimit;
            const remaining = individual?.remainingPercent;
            if (Number.isFinite(remaining) && remaining >= 0 && remaining <= 100 && windows.length < 12)
                windows.push({name:prefix + '个人额度', remaining, resetsAt:timestamp(individual.resetsAt)});
        }
        add(main, '', mirror);
        // A separate meter (for example code review) is not the main allowance.
        const primary = windows[0] ?? null;
        if (meters && typeof meters === 'object' && !Array.isArray(meters)) {
            let scanned = 0;
            for (const key in meters) {
                if (++scanned > 48 || windows.length >= 12) break;
                if (!Object.prototype.hasOwnProperty.call(meters, key)) continue;
                const meter = meters[key], id = typeof meter?.limitId === 'string' && meter.limitId || key;
                if (seen.has(id) || key === mainId) continue;
                const label = text(meter?.limitName, 48) || text(id, 48) || text(key, 48);
                if (!label) continue;
                seen.add(id);
                add(meter, label + ' · ');
            }
        }

        const summary = result?.rateLimitResetCredits;
        const count = summary?.availableCount;
        const availableCount = Number.isSafeInteger(count) && count >= 0 ? count : null;
        const details = summary?.credits;
        // null means count only. Even an empty list is a detailed response:
        // do not let the backend auto-select a card we explicitly filtered out.
        const countOnly = availableCount > 0 && details == null;
        if (availableCount > 0 && Array.isArray(details)) {
            const ids = new Set();
            for (const card of details.slice(0, 64)) {
                if (cards.length >= Math.min(availableCount, 16)) break;
                if (card?.resetType !== 'codexRateLimits' || card.status !== 'available' ||
                    !validId(card.id) || ids.has(card.id)) continue;
                const expiresAt = timestamp(card.expiresAt);
                if (card.expiresAt != null && (!expiresAt || expiresAt * 1000 <= nowMs)) continue;
                ids.add(card.id);
                cards.push({id:card.id, title:text(card.title, 80) || 'Codex 重置卡',
                    description:text(card.description, 240), expiresAt});
            }
        }
        const credits = main?.credits ?? mirror?.credits;
        return {
            primary, windows, availableCount, cards, countOnly,
            accountId:validId(result?.accountId) ? result.accountId : null,
            plan:text(main?.planType ?? mirror?.planType, 48),
            ordinaryUsageAllowed:typeof result?.ordinaryUsageAllowed === 'boolean' ? result.ordinaryUsageAllowed : null,
            balance:credits?.unlimited === true ? '不限量' : text(credits?.balance, 48)
        };
    }

    function percent(value) {
        if (value > 0 && value < 0.1) return '<0.1%';
        if (value < 100 && value > 99.9) return '>99.9%';
        return Number(value.toFixed(1)) + '%';
    }

    function uuid() {
        const random = typeof crypto === 'undefined' ? null : crypto;
        if (typeof random?.randomUUID === 'function') return random.randomUUID();
        // Older WebViews may only expose getRandomValues on a local origin.
        if (typeof random?.getRandomValues !== 'function') throw Error('当前浏览器无法安全生成重置请求编号。');
        const bytes = random.getRandomValues(new Uint8Array(16));
        bytes[6] = (bytes[6] & 15) | 64;
        bytes[8] = (bytes[8] & 63) | 128;
        return Array.from(bytes, (b, i) => ([4, 6, 8, 10].includes(i) ? '-' : '') + b.toString(16).padStart(2, '0')).join('');
    }

    // Generate once per confirmed attempt. A retry of that attempt must
    // carry the original params, including the same idempotency key.
    function redemption(cardId = null) {
        if (cardId !== null && !validId(cardId)) throw Error('重置卡信息无效，请刷新额度。');
        const params = {idempotencyKey:uuid()};
        if (cardId !== null) params.creditId = cardId;
        return params;
    }

    function outcome(value) {
        switch (value) {
            case 'reset': return '远端 Codex 额度已重置。';
            case 'nothingToReset': return '当前没有需要重置的额度，未消耗重置卡。请在额度满足使用条件后再试。';
            case 'noCredit': return '远端账号没有可用的重置卡。';
            case 'alreadyRedeemed': return '这张重置卡已使用。';
            default: return null;
        }
    }

    return Object.freeze({snapshot, percent, redemption, outcome});
})();
