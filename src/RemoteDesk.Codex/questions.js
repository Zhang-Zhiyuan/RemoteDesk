'use strict';

// Only an explicit submit sends an answer. Drafts belong to the live request,
// not a thread ID that may be reused after a reconnect.
const CodexQuestions = (() => {
    const drafts = new WeakMap();
    let currentCard = null;
    const button = id => document.getElementById(id);
    const dialog = () => button('questions');

    function parse(items, asyncMessage = false) {
        if (!Array.isArray(items) || !items.length || items.length > 16) return null;
        const ids = new Set(), questions = [];
        const valid = value => typeof value === 'string' && value.trim() && value.length <= 16384;
        for (const item of items) {
            const id = asyncMessage ? String(questions.length) : item?.id;
            const title = asyncMessage ? item?.title : item?.question;
            if (!valid(id) || ids.has(id) || !valid(title)) return null;
            ids.add(id);
            const options = item.options ?? [];
            if (!Array.isArray(options) || options.length > 32) return null;
            const choices = options.map(option => asyncMessage ? {label:option} : option);
            if (choices.some(c => !valid(c?.label))) return null;
            questions.push({id, title, choices,
                header:valid(item.header) ? item.header : '',
                custom:asyncMessage || !options.length || item.isOther === true,
                secret:item.isSecret === true});
        }
        return questions;
    }

    function node(name, cls, text) {
        const n = document.createElement(name);
        if (cls) n.className = cls;
        if (text) n.textContent = text;
        return n;
    }
    function close(card = currentCard) {
        if (!currentCard || card !== currentCard) return false;
        currentCard = null;
        dialog().close();
        button('questionsBody').replaceChildren();
        button('questionsSubmit').onclick = null;
        return true;
    }
    function show(card, source, questions, respond) {
        if (currentCard || !card.isConnected) return;
        const body = button('questionsBody'), submit = button('questionsSubmit'), hint = button('questionsHint');
        const state = questions.map((q,i) => ({index:-1,text:'',...drafts.get(source)?.[i]}));
        const values = () => state.map(({index,text},i) => index < 0 ? text : questions[i].choices[index].label);
        const update = () => {
            const answered = values().filter(v => v.trim()).length;
            submit.disabled = answered !== questions.length;
            hint.textContent = '已回答 ' + answered + ' / ' + questions.length;
            drafts.set(source,state.map((answer,i) => questions[i].secret ? null : {...answer}));
        };
        body.replaceChildren();
        questions.forEach((q,i) => {
            const section = node('fieldset'), label = node('legend','', (i+1) + '. ' + (q.header || '问题'));
            const prompt = node('div','questionPrompt');
            prompt.textContent = q.title;
            section.append(label,prompt);
            const answer = state[i], options = [];
            let input;
            q.choices.forEach(({label,description},j) => {
                const choice = node('label','answerOption'), radio = node('input'), content = node('span');
                radio.type = 'radio'; radio.name = 'answer-' + i; radio.checked = answer.index === j;
                content.append(node('strong','',label));
                if (typeof description === 'string' && description.trim()) content.append(node('small','',description));
                radio.onchange = () => {
                    if (!radio.checked) return;
                    answer.index = j;
                    if (input) input.value = answer.text = '';
                    update();
                };
                options.push(radio);
                choice.append(radio,content); section.append(choice);
            });
            if (q.custom) {
                input = node(q.secret ? 'input' : 'textarea','answerText');
                if (q.secret) {
                    input.type = 'password';
                    section.append(node('small','secretNote','内容会发送给远端 Codex，离开此窗口后需要重新填写。'));
                } else input.rows = 2;
                input.autocomplete = 'off'; input.spellcheck = false; input.maxLength = 8000;
                input.placeholder = options.length ? '其他 · 自己填写' : '输入回答';
                input.setAttribute('aria-label',q.title);
                input.value = answer.text;
                input.oninput = () => {
                    answer.text = input.value;
                    answer.index = -1;
                    for (const option of options) option.checked = false;
                    update();
                };
                section.append(input);
            }
            body.append(section);
        });
        currentCard = card;
        button('questionsLater').onclick = () => close();
        dialog().oncancel = e => {e.preventDefault(); close();};
        submit.onclick = function submitAnswers() {
            if (submit.onclick !== submitAnswers || currentCard !== card || submit.disabled || !card.isConnected) return;
            const answers = Object.create(null), selected = values();
            if (selected.some(v => !v.trim())) return;
            questions.forEach((q,i) => {answers[q.id] = {answers:[selected[i]]};});
            const payload = card.dataset.question === 'async' ? steerText(questions,answers) : answers;
            if (new TextEncoder().encode(JSON.stringify(payload)).length > 220 * 1024) {
                hint.textContent = '回答过长，请精简。'; return;
            }
            submit.disabled = true;
            drafts.delete(source);
            close(card);
            return respond(payload);
        };
        update();
        dialog().showModal();
        body.scrollTop = 0;
    }
    function steerText(questions, answers) {
        return questions.map(q => (questions.length > 1 ? q.title + '\n' : '') + answers[q.id].answers[0]).join('\n\n');
    }
    function create(source, questions, respond) {
        const card = node('section','questionCard');
        const open = node('button','primary',questions.length > 1 ? '回答 ' + questions.length + ' 个问题' : '回答问题');
        open.type = 'button';
        card.openQuestions = open.onclick = () => show(card,source,questions,respond);
        card.append(node('span','',questions[0].title),open);
        return card;
    }
    return {parse, create, close};
})();
