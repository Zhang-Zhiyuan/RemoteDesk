const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const {webcrypto} = require('node:crypto');

const source = fs.readFileSync(path.join(__dirname, '../src/RemoteDesk.Codex/quota.js'), 'utf8');
const script = new vm.Script(source + '\nCodexQuota');
const load = crypto => script.runInNewContext({crypto});
const quota = load(webcrypto);
const now = 1800000000;
const snapshot = reply => structuredClone(quota.snapshot(reply, now * 1000));
const card = {id:'opaque-id', resetType:'codexRateLimits', status:'available', expiresAt:now + 1};
const summary = (availableCount, credits) => snapshot({rateLimitResetCredits:{availableCount, credits}});

test('normalizes actual periods and Unix seconds, with no inferred permission to send', () => {
    const data = snapshot({rateLimits:{
        planType:'plus', credits:{balance:'12.340', unlimited:false},
        primary:{usedPercent:8, windowDurationMins:300, resetsAt:now + 250},
        secondary:{usedPercent:100, windowDurationMins:10080, resetsAt:now - 20}
    }, accountId:'account-A'});
    assert.deepEqual(data.windows, [
        {name:'5 小时', remaining:92, resetsAt:now + 250},
        {name:'每周', remaining:0, resetsAt:now - 20}
    ]);
    assert.equal(data.accountId, 'account-A');
    assert.equal(data.plan, 'plus');
    assert.equal(data.balance, '12.340');
    assert.equal(data.ordinaryUsageAllowed, null);
    assert.equal(data.availableCount, null);
    assert.equal(data.countOnly, false);
    assert.deepEqual(data.cards, []);
});

test('individual budgets use remaining percent directly, not used percent', () => {
    const data = snapshot({rateLimits:{individualLimit:{remainingPercent:62, resetsAt:now + 600}}});
    assert.deepEqual(data.windows,[{name:'个人额度',remaining:62,resetsAt:now+600}]);
});

test('an unrelated meter never becomes the Codex badge, and compact percentages preserve the limits', () => {
    const extra = {review:{limitName:'Review',primary:{usedPercent:17}}};
    assert.equal(snapshot({rateLimitsByLimitId:extra}).primary,null);
    const personal = snapshot({rateLimits:{individualLimit:{remainingPercent:12.3456789}},rateLimitsByLimitId:extra});
    assert.equal(quota.percent(personal.primary.remaining),'12.3%');
    assert.deepEqual([0,0.001,2.5,99.999,100].map(quota.percent),['0%','<0.1%','2.5%','>99.9%','100%']);
});

test('single and multi-bucket replies show Codex once and keep other meters distinct', () => {
    const codex = {limitId:'codex', primary:{usedPercent:0, windowDurationMins:30},
        secondary:{usedPercent:25, windowDurationMins:1440}, credits:{unlimited:true}};
    const byId = {codex, other:{limitId:'other', limitName:'Test', primary:{usedPercent:124, windowDurationMins:2880}},
        duplicate:{limitId:'other', primary:{usedPercent:84}}};
    for (const rateLimits of [undefined, codex, {primary:codex.primary}]) {
        const data = snapshot({rateLimits, rateLimitsByLimitId:byId, ordinaryUsageAllowed:false});
        assert.deepEqual(data.windows, [
            {name:'30 分钟', remaining:100, resetsAt:null},
            {name:'每天', remaining:75, resetsAt:null},
            {name:'Test · 2 天', remaining:0, resetsAt:null}
        ]);
        assert.equal(data.balance, '不限量');
        assert.equal(data.ordinaryUsageAllowed, false);
    }
});

test('unavailable fields are not percentages, automatic renewals, or extra credits', () => {
    for (const invalid of [undefined, null, -1, '0', false, NaN, Infinity, {}]) {
        const data = snapshot({ordinaryUsageAllowed:0, rateLimits:{limitId:{toString:null},
            primary:{usedPercent:invalid}, secondary:null, credits:{balance:invalid === '0' ? {} : invalid}}});
        assert.deepEqual(data.windows, []);
        assert.equal(data.ordinaryUsageAllowed, null);
        assert.equal(data.balance, '');
    }
    const missing = snapshot({rateLimits:{primary:{usedPercent:50, resetsAt:'bad'}}});
    assert.deepEqual(missing.windows,[{name:'主额度', remaining:50, resetsAt:null}]);
    assert.deepEqual(snapshot(null),snapshot({}));
});

test('only a positive count with absent details permits server selection', () => {
    for (const count of [null, undefined, false, '2', -1, 1.1, Infinity, Number.MAX_SAFE_INTEGER + 1]) {
        const data = summary(count, [card]);
        assert.equal(data.availableCount, null);
        assert.deepEqual(data.cards, []);
        assert.equal(data.countOnly, false);
    }
    assert.equal(summary(0, null).countOnly, false);
    assert.deepEqual(summary(0, [card]).cards, []);
    assert.equal(summary(2, null).countOnly, true);
    assert.equal(snapshot({rateLimitResetCredits:{availableCount:1}}).countOnly, true);
    for (const details of [[], {}, '[]', [{...card, status:'unknown'}]]) {
        const data = summary(2, details);
        assert.equal(data.countOnly, false);
        assert.deepEqual(data.cards, []);
    }
});

test('cards require an available Codex reset with a valid opaque ID and a future or absent expiry', () => {
    const details = [null, {}, {...card, resetType:'unknown'}, {...card, status:'redeemed'},
        {...card, status:'redeeming'}, {...card, expiresAt:now}, {...card, expiresAt:now - 1},
        {...card, expiresAt:'invalid'}, {...card, expiresAt:0}, {...card, id:' '},
        {...card, id:'a'.repeat(513)}, {...card, id:'a\nb'},
        {...card, title:' One ', description:'Line 1\nLine 2'}, card,
        {...card, id:'forever', expiresAt:null}];
    const data = summary(6, details);
    assert.equal(data.availableCount, 6);
    assert.equal(data.countOnly, false);
    assert.deepEqual(data.cards, [
        {id:card.id, title:'One', description:'Line 1 Line 2', expiresAt:now + 1},
        {id:'forever', title:'Codex 重置卡', description:'', expiresAt:null}
    ]);
});

test('oversized lists and display strings are bounded without truncating identifiers', () => {
    const long = 'a'.repeat(8192);
    const credits = Array.from({length:250}, (_, i) => ({...card, id:'id'+i, title:long, description:long}));
    const buckets = Object.fromEntries(credits.map(c => [c.id, {limitName:long, primary:{usedPercent:10}}]));
    const data = snapshot({rateLimitsByLimitId:buckets, rateLimitResetCredits:{availableCount:250, credits}});
    assert.equal(data.windows.length, 12);
    assert.ok(data.windows.every(w => w.name.length < 80));
    assert.equal(data.cards.length, 16);
    assert.ok(data.cards.every(c => c.title.length <= 80 && c.description.length <= 240));
    assert.equal(summary(1, credits).cards.length, 1);
});

test('a confirmed attempt has one RFC 4122 idempotency key and at most one unmodified card ID', () => {
    const one = quota.redemption('test/credit:123');
    const two = quota.redemption();
    const uuid = /^[a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/;
    assert.match(one.idempotencyKey, uuid);
    assert.match(two.idempotencyKey, uuid);
    assert.notEqual(one.idempotencyKey, two.idempotencyKey);
    assert.equal(one.creditId, 'test/credit:123');
    assert.deepEqual(Object.keys(two), ['idempotencyKey']);
    assert.equal(quota.redemption('opaque code ✅').creditId, 'opaque code ✅');
    for (const invalid of [0, false, {}, '', ' ', '\n', 'a\u0085b', '\ud800', 'a'.repeat(513)])
        assert.throws(() => quota.redemption(invalid), /重置卡/);
});

test('older WebView fallback uses cryptographic random bytes or declines to create a request', () => {
    const older = load({getRandomValues:bytes => bytes.fill(255)});
    assert.equal(older.redemption(null).idempotencyKey, 'ffffffff-ffff-4fff-bfff-ffffffffffff');
    assert.throws(() => load(undefined).redemption(), /安全/);
});

test('redemption outcomes are distinct and unknown outcomes are never treated as success', () => {
    assert.match(quota.outcome('reset'), /已重置/);
    assert.match(quota.outcome('nothingToReset'), /没有需要重置/);
    assert.match(quota.outcome('noCredit'), /没有可用/);
    assert.match(quota.outcome('alreadyRedeemed'), /已使用/);
    for (const unknown of ['ok', 'toString', '__proto__', true, null, {outcome:'reset'}])
        assert.equal(quota.outcome(unknown), null);
});
