'use strict';
// Keep grammar matching off the UI thread and out of the SSH event loop.
importScripts('prism.min.js');

const aliases = new Map([
    ['ps1','powershell'], ['pwsh','powershell'], ['c++','cpp'], ['c#','csharp'],
    ['shellscript','bash'], ['zsh','bash'], ['jsx','javascript'], ['tsx','typescript']
]);
const colors = new Set(['comment','string','keyword','boolean','number','function','class-name',
    'builtin','operator','attr-name','attr-value','property','tag','deleted','inserted','variable']);

function colorize(language, source) {
    if (typeof source !== 'string' || !source.length || source.length > 32768) return [];
    const id = aliases.get(language) || language;
    if (!Object.prototype.hasOwnProperty.call(Prism.languages,id)) return [];
    const grammar = Prism.languages[id];
    if (!grammar || typeof grammar !== 'object') return [];
    const parts = [];
    function collect(value, color = '') {
        if (parts.length > 1800) return;
        if (typeof value === 'string') {
            const previous = parts[parts.length - 1];
            if (previous && previous[0] === color) previous[1] += value;
            else parts.push([color,value]);
        } else if (Array.isArray(value)) {
            for (const item of value) collect(item,color);
        } else {
            const type = value.type === 'key' ? 'property' : value.type;
            const aliases = Array.isArray(value.alias) ? value.alias : [value.alias];
            collect(value.content,colors.has(type) ? type : aliases.find(name => colors.has(name)) || color);
        }
    }
    collect(Prism.tokenize(source,grammar));
    return parts.length <= 1800 ? parts : [];
}

self.onmessage = ({data}) => {
    try { self.postMessage(colorize(data.language,data.source)); }
    catch { self.postMessage([]); }
};
