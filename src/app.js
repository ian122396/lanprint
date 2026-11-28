"use strict";

const el = id => document.getElementById(id);
const captions = {
    queued: "排队中", sending: "正在提交", submitted: "已交给 Windows 队列",
    failed: "提交失败", cancelled: "已取消", uncertain: "待核对"
};
const state = { config: null, draft: null, previewPage: 1, loadingFile: false, sending: false, unlock: 0, jobRequest: 0 };

function node(tag, text, classes) {
    const item = document.createElement(tag);
    if (text != null) item.textContent = text;
    if (classes) item.className = classes;
    return item;
}
function clear(item) { item.textContent = ""; }
async function api(path, data, file) {
    const headers = {};
    const options = { credentials: "same-origin", cache: "no-store", headers };
    if (data !== undefined || file) {
        options.method = "POST";
        headers["X-LanPrint"] = "1";
        headers["Content-Type"] = file ? "application/octet-stream" : "application/json";
        if (file) headers["X-File-Name"] = encodeURIComponent(file.name);
        options.body = file || JSON.stringify(data);
    }
    const response = await fetch(path, options);
    let result;
    try { result = await response.json(); } catch (_) { result = {}; }
    if (!response.ok) {
        const error = new Error(result.error || "请求失败，请稍后再试。");
        error.status = response.status;
        throw error;
    }
    return result;
}
function signOutView() {
    state.unlock++;
    state.config = null;
    state.draft = null;
    state.loadingFile = state.sending = false;
    el("workspace").hidden = el("nav").hidden = true;
    el("login").hidden = false;
    el("code").value = "";
    el("file").value = "";
    clear(el("jobs"));
    document.querySelectorAll("dialog").forEach(closeDialog);
}
function fill(select, options) {
    const selected = select.value;
    clear(select);
    options.forEach(([value, label]) => {
        const option = node("option", label);
        option.value = value;
        select.appendChild(option);
    });
    if (options.some(option => option[0] === selected)) select.value = selected;
}
function adjust() {
    const printer = state.config.printers.find(p => p.name === el("printer").value);
    const standard = ["default", "打印机默认"];
    fill(el("paper"), [standard].concat(printer ? printer.sizes.map(size => [size, size]) : []));
    fill(el("color"), [standard].concat(printer && printer.color ? [["mono", "黑白"], ["color", "彩色"]] : []));
    fill(el("duplex"), [standard].concat(printer && printer.duplex ?
        [["one", "单面"], ["long", "双面 · 长边"], ["short", "双面 · 短边"]] : []));
    el("submit").disabled = !state.draft || !printer || state.config.paused || state.sending || state.loadingFile;
}
function updateWorkspace() {
    const config = state.config;
    el("login").hidden = el("connection").hidden = true;
    el("workspace").hidden = el("nav").hidden = false;
    el("manage").hidden = !config.admin;
    el("availability").textContent = config.paused ? "已暂停接单" : config.printers.length + " 台可选打印机";
    const banner = config.paused ? "管理员已暂停接收新任务，已排队任务继续处理。" :
        config.printers.length ? "" : (config.admin ? "在「打印设置」中勾选需要开放的打印机。" : "当前没有开放的打印机，请联系管理员。");
    el("banner").textContent = banner;
    el("banner").hidden = !banner;
    fill(el("printer"), config.printers.length ? config.printers.map(p => [p.name,
        p.name + (p.capabilitiesKnown === false ? "（联机待确认）" : "")]) : [["", "暂无可用打印机"]]);
    el("file-rules").textContent = (config.office ? "PDF、JPG、PNG、DOCX、PPTX、XLSX" : "PDF、JPG、PNG") +
        " · 单文件 " + config.maxMB + " MB";
    el("file").accept = ".pdf,.jpg,.jpeg,.png" + (config.office ? ",.docx,.pptx,.xlsx" : "");
    showDraft();
}
async function initialize() {
    try {
        state.config = await api("/api/bootstrap");
        updateWorkspace();
        await loadJobs();
    } catch (error) {
        el("connection").hidden = true;
        signOutView();
        if (error.status !== 401) el("login-error").textContent = error.message;
    }
}
function showDraft() {
    const draft = state.draft;
    el("drop").hidden = Boolean(draft);
    el("preview").hidden = !draft;
    if (draft) {
        el("filename").textContent = draft.name;
        const page = state.previewPage;
        el("page-count").textContent = draft.count + " 页" + (draft.office ? " · 已转换为 PDF" : " · 首页预览");
        el("preview-pages").hidden = !draft.office || draft.count === 1;
        el("preview-prev").disabled = page === 1;
        el("preview-next").disabled = page === draft.count;
        el("preview-page").textContent = "第 " + page + " 页，共 " + draft.count + " 页";
        const image = el("image");
        const src = "/api/preview/" + draft.id + (page > 1 ? "?page=" + page : "");
        if (image.getAttribute("src") !== src) {
            el("preview-status").hidden = true;
            image.alt = "文件第 " + page + " 页预览";
            image.src = src;
        }
    } else {
        el("image").removeAttribute("src");
    }
    adjust();
}
function setDraft(draft) {
    state.draft = draft;
    state.previewPage = 1;
    el("upload-status").textContent = "";
    el("print-status").textContent = "";
    el("pages").value = "";
}
async function upload(file) {
    if (!file || state.loadingFile || state.sending || state.config.paused) return;
    if (file.size > state.config.maxMB * 1048576) {
        el("upload-status").textContent = "文件超过 " + state.config.maxMB + " MB。";
        return;
    }
    const epoch = state.unlock;
    state.loadingFile = true;
    el("upload-status").textContent = /\.(docx|pptx|xlsx)$/i.test(file.name)
        ? "正在上传、转换为 PDF 并生成预览…" : "正在上传并生成预览…";
    adjust();
    try {
        const draft = await api("/api/uploads", undefined, file);
        if (state.unlock !== epoch) return;
        setDraft(draft);
    } catch (error) {
        if (state.unlock === epoch) el("upload-status").textContent = error.message;
    } finally {
        if (state.unlock === epoch) {
            state.loadingFile = false;
            el("file").value = "";
            showDraft();
        }
    }
}
async function recallJob(id) {
    if (state.loadingFile || state.sending || state.config.paused) return;
    if (state.draft && !window.confirm("要用这份历史文件替换当前待打印文件吗？")) return;
    const epoch = state.unlock;
    state.loadingFile = true;
    adjust();
    try {
        const draft = await api("/api/recall/" + id, {});
        if (state.unlock !== epoch) return;
        setDraft(draft);
        el("copies").value = "1";
        el("upload-title").scrollIntoView({ block: "start" });
    } catch (error) {
        if (state.unlock === epoch) el("job-message").textContent = error.message;
    } finally {
        if (state.unlock === epoch) {
            state.loadingFile = false;
            showDraft();
        }
    }
}
function rangeLabel(pages) {
    const groups = [];
    let first = pages[0], last = first;
    pages.slice(1).concat([null]).forEach(page => {
        if (page === last + 1) { last = page; return; }
        groups.push(first === last ? String(first) : first + "–" + last);
        first = last = page;
    });
    return groups.join(", ");
}
async function loadJobs() {
    if (!state.config) return;
    const request = ++state.jobRequest;
    const epoch = state.unlock;
    try {
        const items = await api("/api/jobs");
        if (epoch !== state.unlock || request !== state.jobRequest) return;
        const list = el("jobs");
        clear(list);
        el("job-message").textContent = items.length ? "" : "还没有打印记录。";
        items.forEach(job => {
            const li = node("li");
            const info = node("div", null, "job-meta");
            const when = new Date(job.created * 1000).toLocaleString();
            info.appendChild(node("strong", job.name));
            info.appendChild(node("div", [job.printer, job.copies + " 份", "第 " + rangeLabel(job.pages) + " 页", when].join(" · "), "job-detail"));
            if (job.spoolId) info.appendChild(node("div", "Windows 任务号 " + job.spoolId, "job-detail"));
            if (job.note) info.appendChild(node("div", job.note, "job-detail"));
            li.appendChild(info);
            const action = node("div", null, "job-status");
            action.appendChild(node("span", captions[job.state] || job.state, "pill " + job.state));
            if (job.state === "queued") {
                const button = node("button", "取消", "link");
                button.type = "button";
                button.addEventListener("click", async () => {
                    try { await api("/api/cancel/" + job.id, {}); await loadJobs(); }
                    catch (error) { el("job-message").textContent = error.message; }
                });
                action.appendChild(node("br"));
                action.appendChild(button);
            }
            if (job.canRecall) {
                const button = node("button", "再次打印", "link");
                button.type = "button";
                button.disabled = state.config.paused;
                button.addEventListener("click", () => recallJob(job.id));
                action.appendChild(node("br"));
                action.appendChild(button);
            }
            li.appendChild(action);
            list.appendChild(li);
        });
    } catch (error) {
        if (state.unlock !== epoch) return;
        if (error.status === 401) signOutView();
        else el("job-message").textContent = error.message;
    }
}
function openDialog(dialog) {
    if (typeof dialog.showModal === "function") dialog.showModal();
    else dialog.setAttribute("open", "");
}
function closeDialog(dialog) {
    if (typeof dialog.close === "function") dialog.close();
    else dialog.removeAttribute("open");
}
async function settings() {
    const dialog = el("settings-dialog");
    const list = el("installed");
    clear(list);
    el("save-settings").disabled = true;
    el("settings-status").textContent = "正在读取打印机…";
    openDialog(dialog);
    try {
        const config = await api("/api/settings");
        const installed = new Map(config.installed.map(printer => [printer.name, printer]));
        const names = Array.from(installed.keys()).concat(config.enabled.filter(name => !installed.has(name)));
        if (!names.length) list.appendChild(node("p", "当前运行账户未发现可用的物理打印机。"));
        names.forEach(name => {
            const label = node("label", null, "check");
            const box = node("input");
            box.type = "checkbox";
            box.value = name;
            box.checked = config.enabled.indexOf(name) >= 0;
            label.appendChild(box);
            const printer = installed.get(name);
            const status = !printer ? "（当前未发现）" : printer.capabilitiesKnown === false ? "（联机待确认）" : "";
            label.appendChild(node("span", name + status));
            list.appendChild(label);
        });
        el("paused").checked = config.paused;
        el("max-mb").value = config.maxMB;
        el("save-settings").disabled = false;
        el("settings-status").textContent = "";
    } catch (error) { el("settings-status").textContent = error.message; }
}
el("login-form").addEventListener("submit", async event => {
    event.preventDefault();
    el("login-error").textContent = "";
    const button = event.currentTarget.querySelector("button");
    button.disabled = true;
    try { await api("/api/login", { code: el("code").value }); await initialize(); }
    catch (error) { el("login-error").textContent = error.message; }
    finally { button.disabled = false; }
});
el("print-form").addEventListener("submit", async event => {
    event.preventDefault();
    if (!state.draft || state.sending) return;
    const epoch = state.unlock;
    const id = state.draft.id;
    state.sending = true;
    adjust();
    el("print-status").textContent = "正在提交…";
    try {
        const options = {};
        ["printer", "pages", "paper", "color", "duplex"].forEach(key => { options[key] = el(key).value; });
        options.copies = Number(el("copies").value);
        const job = await api("/api/submit/" + id, options);
        if (state.unlock !== epoch) return;
        el("print-status").textContent = captions[job.state] || "已接收任务。";
        state.draft = null;
        await loadJobs();
    } catch (error) {
        if (state.unlock === epoch) el("print-status").textContent = error.message;
    } finally {
        if (state.unlock === epoch) {
            state.sending = false;
            showDraft();
        }
    }
});
el("settings-form").addEventListener("submit", async event => {
    event.preventDefault();
    const button = el("save-settings");
    button.disabled = true;
    try {
        await api("/api/settings", {
            paused: el("paused").checked,
            maxMB: Number(el("max-mb").value),
            printers: Array.from(el("installed").querySelectorAll(":checked"), box => box.value)
        });
        state.config = await api("/api/bootstrap");
        updateWorkspace();
        closeDialog(el("settings-dialog"));
    } catch (error) { el("settings-status").textContent = error.message; }
    finally { button.disabled = false; }
});
el("logout").addEventListener("click", async () => {
    try { await api("/api/logout", {}); signOutView(); }
    catch (error) {
        if (error.status === 401) signOutView();
        else el("print-status").textContent = error.message;
    }
});
el("file").addEventListener("change", event => upload(event.target.files[0]));
el("preview-prev").addEventListener("click", () => { state.previewPage--; showDraft(); });
el("preview-next").addEventListener("click", () => { state.previewPage++; showDraft(); });
el("image").addEventListener("error", () => {
    if (state.draft) {
        el("preview-status").textContent = "此页预览加载失败，请稍后重新打开。";
        el("preview-status").hidden = false;
    }
});
el("change").addEventListener("click", () => {
    if (!state.sending) { state.draft = null; showDraft(); el("file").click(); }
});
el("drop").addEventListener("dragover", event => { event.preventDefault(); el("drop").classList.add("drag"); });
el("drop").addEventListener("dragleave", () => el("drop").classList.remove("drag"));
el("drop").addEventListener("drop", event => {
    event.preventDefault();
    el("drop").classList.remove("drag");
    upload(event.dataTransfer.files[0]);
});
el("printer").addEventListener("change", adjust);
el("manage").addEventListener("click", settings);
el("refresh").addEventListener("click", initialize);
el("address").addEventListener("change", () => drawAddressQr(el("qr"), el("address").value));
el("share").addEventListener("click", () => {
    const addresses = state.config.addresses;
    fill(el("address"), addresses.map(value => [value, value]));
    if (addresses.indexOf(location.origin + "/") >= 0) el("address").value = location.origin + "/";
    el("address").hidden = el("qr").hidden = !addresses.length;
    el("share-empty").hidden = Boolean(addresses.length);
    if (addresses.length) drawAddressQr(el("qr"), el("address").value);
    openDialog(el("share-dialog"));
});
document.querySelectorAll("dialog .close").forEach(button => {
    button.addEventListener("click", () => closeDialog(button.closest("dialog")));
});
setInterval(() => { if (!document.hidden) loadJobs(); }, 3200);
initialize();
