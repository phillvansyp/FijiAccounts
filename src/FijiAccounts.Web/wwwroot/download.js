window.accountIsland = window.accountIsland || {};
window.accountIsland.downloadText = (filename, text, mimeType) => {
    const blob = new Blob([text], { type: mimeType });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = filename;
    link.click();
    URL.revokeObjectURL(url);
};


window.accountIsland.downloadBase64 = (filename, base64, mimeType) => {
    const bytes = Uint8Array.from(atob(base64), character => character.charCodeAt(0));
    const blob = new Blob([bytes], { type: mimeType });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = filename;
    link.click();
    URL.revokeObjectURL(url);
};

window.accountIsland.openGoogleSheets = async (text) => {
    window.open('https://sheets.new', '_blank', 'noopener');
    try {
        await navigator.clipboard.writeText(text);
    } catch {
        const field = document.createElement('textarea');
        field.value = text;
        field.style.position = 'fixed';
        field.style.opacity = '0';
        document.body.appendChild(field);
        field.select();
        document.execCommand('copy');
        field.remove();
    }
};

window.accountIsland.saveReportView = (storageKey, suggestedName, view) => {
    const entered = window.prompt('Save report as', suggestedName);
    const name = entered?.trim();
    if (!name) return null;
    let saved = [];
    try {
        saved = JSON.parse(localStorage.getItem(storageKey) || '[]');
        if (!Array.isArray(saved)) saved = [];
    } catch {
        saved = [];
    }
    const item = { ...view, name };
    const existing = saved.findIndex(candidate =>
        candidate.kind === item.kind && String(candidate.name).toLowerCase() === name.toLowerCase());
    if (existing >= 0) saved[existing] = item;
    else saved.push(item);
    localStorage.setItem(storageKey, JSON.stringify(saved));
    return name;
};

window.accountIsland.getReportViews = (storageKey, kind) => {
    try {
        const saved = JSON.parse(localStorage.getItem(storageKey) || '[]');
        return Array.isArray(saved)
            ? saved.filter(item => item.kind === kind)
                .sort((left, right) => String(left.name).localeCompare(String(right.name)))
            : [];
    } catch {
        return [];
    }
};
