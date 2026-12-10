"use strict";

const el = id => document.getElementById(id);
const captions = {
    queued: "排队中", sending: "正在提交", submitted: "已交给 Windows 队列",
    failed: "提交失败", cancelled: "已取消", uncertain: "待核对"
};
const ippStates = {3: "设备排队中", 4: "设备暂挂", 5: "设备处理中", 6: "设备已暂停",
    7: "设备已取消", 8: "设备已终止", 9: "设备报告完成"};
const ippReasons = {
    "media-empty": "纸盒缺纸", "media-needed": "需要指定纸张", "media-jam": "卡纸",
    "door-open": "机盖打开", "paused": "设备暂停", "printer-stopped": "打印机已暂停",
    "completed-with-errors": "完成时有错误", "completed-with-warnings": "完成时有警告"
};
function reasonText(reasons) {
    return Array.from(new Set(reasons.map(reason => ippReasons[reason.replace(/-(error|warning|report)$/, "")] || reason))).join("、");
}
const state = { config: null, draft: null, previewPage: 1, textMode: false, loadingFile: false, sending: false, unlock: 0, jobRequest: 0 };
let accessDraft = null;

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
    state.textMode = false;
    state.loadingFile = state.sending = false;
    el("workspace").hidden = el("nav").hidden = true;
    el("login").hidden = false;
    el("code").value = "";
    el("username").value = "";
    el("file").value = "";
    el("print-text").value = "";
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
    const ippPdfRequired = printer && printer.ippDirect && state.draft && !state.draft.pagePreview;
    const allPagesOnly = printer && printer.ippDirect && !printer.pageRanges;
    el("pages").disabled = Boolean(allPagesOnly);
    el("ipp-print-note").textContent = ippPdfRequired ? "IPP 直连需要 PDF、Office 文件或粘贴文本。" :
        allPagesOnly ? "这台 IPP 打印机仅支持整份打印。" : "";
    el("submit").disabled = !state.draft || !printer || ippPdfRequired || state.config.paused || state.sending || state.loadingFile;
    el("prepare-text").disabled = state.config.paused || state.loadingFile;
    el("file-mode").disabled = el("text-mode").disabled = state.loadingFile;
}
function updateWorkspace() {
    const config = state.config;
    el("login").hidden = el("connection").hidden = true;
    el("workspace").hidden = el("nav").hidden = false;
    el("manage").hidden = !config.admin;
    el("availability").textContent = config.paused ? "已暂停接单" : config.printers.length + " 台可选打印机";
    const banner = config.paused ? "管理员已暂停接收新任务，已排队任务继续处理。" :
        config.printers.length ? "" : (config.admin ? "在「打印设置」中勾选需要开放的打印机。" : "当前账号没有可用打印机，请联系管理员。");
    el("banner").textContent = banner;
    el("banner").hidden = !banner;
    fill(el("printer"), config.printers.length ? config.printers.map(p => [p.name,
        p.name + (p.ippDirect ? "（IPP 直连）" : p.capabilitiesKnown === false ? "（联机待确认）" : "")]) : [["", "暂无可用打印机"]]);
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
    el("input-modes").hidden = Boolean(draft);
    el("drop").hidden = Boolean(draft) || state.textMode;
    el("text-form").hidden = Boolean(draft) || !state.textMode;
    el("file-mode").setAttribute("aria-pressed", String(!state.textMode));
    el("text-mode").setAttribute("aria-pressed", String(state.textMode));
    el("preview").hidden = !draft;
    if (draft) {
        el("filename").textContent = draft.name;
        const page = state.previewPage;
        el("page-count").textContent = draft.count + " 页" + (draft.text ? " · A4 纵向" : draft.office ? " · 已转换为 PDF" : "");
        el("preview-pages").hidden = !(draft.pagePreview || draft.office) || draft.count === 1;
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
    state.textMode = Boolean(draft.text);
    state.previewPage = 1;
    el("upload-status").textContent = "";
    el("print-status").textContent = "";
    el("pages").value = "";
}
function upload(file) {
    if (!file || state.loadingFile || state.sending || state.config.paused) return;
    if (file.size > state.config.maxMB * 1048576) {
        el("upload-status").textContent = "文件超过 " + state.config.maxMB + " MB。";
        return;
    }
    const message = /\.(docx|pptx|xlsx)$/i.test(file.name)
        ? "正在上传、转换为 PDF 并生成预览…" : "正在上传并生成预览…";
    return prepareDraft(() => api("/api/uploads", undefined, file), message);
}
async function prepareDraft(request, message) {
    if (!state.config || state.loadingFile || state.sending || state.config.paused) return;
    const epoch = state.unlock;
    state.loadingFile = true;
    el("upload-status").textContent = message;
    adjust();
    try {
        const draft = await request();
        if (state.unlock !== epoch) return;
        setDraft(draft);
        if (draft.text) el("print-text").value = "";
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
            if (job.ippStatus) {
                const status = job.ippStatus;
                info.appendChild(node("div", "IPP 任务号 " + status.id, "job-detail"));
                if (status.jobReasons && status.jobReasons.length)
                    info.appendChild(node("div", "任务报告 " + reasonText(status.jobReasons), "job-detail"));
                if (status.printerReasons && status.printerReasons.length)
                    info.appendChild(node("div", "打印机报告 " + reasonText(status.printerReasons), "job-detail"));
                if (job.ippStatusUnavailable) info.appendChild(node("div", "设备状态暂时无法更新", "job-detail"));
            }
            if (job.note) info.appendChild(node("div", job.note, "job-detail"));
            li.appendChild(info);
            const action = node("div", null, "job-status");
            const caption = job.ippStatus ? ippStates[job.ippStatus.state] || "设备已接单" :
                job.ipp && job.state === "sending" ? "正在提交到设备" : captions[job.state] || job.state;
            action.appendChild(node("span", caption, "pill " + job.state));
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
                button.addEventListener("click", () => {
                    if (job.ipp && (job.state === "uncertain" || (job.ippStatus && job.ippStatus.state < 7)) &&
                        !window.confirm("设备可能仍会打印原任务。已核对设备任务和实际出纸，继续创建新草稿？")) return;
                    recallJob(job.id);
                });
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
    const repair = el("repair-printer");
    clear(list);
    clear(repair);
    repair.appendChild(node("option", "选择打印机"));
    repair.firstChild.value = "";
    repair.disabled = el("repair-button").disabled = true;
    el("repair-status").textContent = "";
    el("save-settings").disabled = true;
    el("settings-status").textContent = "正在读取打印机…";
    openDialog(dialog);
    try {
        const config = await api("/api/settings");
        const installed = new Map(config.installed.map(printer => [printer.name, printer]));
        installed.forEach((_, name) => {
            const option = node("option", name);
            option.value = name;
            repair.appendChild(option);
        });
        repair.disabled = !installed.size;
        const names = new Set(Array.from(installed.keys()).concat(config.enabled, Object.keys(config.ippUris)));
        if (!names.size) list.appendChild(node("p", "当前运行账户未发现可用的物理打印机。"));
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
            const addressLabel = node("label", "IPP 直连（填打印机 IP，留空使用 Windows 队列）");
            const address = node("input");
            address.type = "text";
            address.maxLength = 512;
            address.placeholder = "打印机 IP 或完整 IPP/IPPS 地址";
            address.setAttribute("aria-label", name + " 的打印机 IP 或 IPP 地址");
            address.value = Object.prototype.hasOwnProperty.call(config.ippUris, name) ? config.ippUris[name] : "";
            address.dataset.ippPrinter = name;
            addressLabel.appendChild(address);
            list.appendChild(addressLabel);
            if (Object.prototype.hasOwnProperty.call(config.ippResolved, name) && config.ippResolved[name] !== address.value)
                list.appendChild(node("small", "已检测到 " + config.ippResolved[name]));
        });
        el("paused").checked = config.paused;
        el("max-mb").value = config.maxMB;
        el("save-settings").disabled = false;
        el("settings-status").textContent = "";
    } catch (error) { el("settings-status").textContent = error.message; }
}
function accessField(caption, value, maxLength, secret, onChange) {
    const label = node("label", caption);
    const field = node("input");
    field.value = value || "";
    field.maxLength = maxLength;
    field.required = !secret;
    if (secret) {
        field.type = "password";
        field.autocomplete = "new-password";
    }
    field.addEventListener("input", () => onChange(field.value));
    label.appendChild(field);
    return label;
}
function accessCheck(caption, checked, onChange) {
    const label = node("label", null, "check");
    const input = node("input");
    input.type = "checkbox";
    input.checked = checked;
    input.addEventListener("change", () => onChange(input.checked));
    label.appendChild(input);
    label.appendChild(node("span", caption));
    return label;
}
function accessChoices(title, choices, selected, onChange) {
    const fields = node("fieldset");
    fields.appendChild(node("legend", title));
    if (!choices.length) fields.appendChild(node("small", "暂无可选项。"));
    choices.forEach(([value, caption]) => fields.appendChild(accessCheck(caption, selected.includes(value), checked => {
        selected = checked ? selected.concat(value) : selected.filter(item => item !== value);
        onChange(selected);
    })));
    return fields;
}
function accessItem(remove) {
    const item = node("div", null, "access-item");
    const button = node("button", "移除", "link");
    button.type = "button";
    button.addEventListener("click", remove);
    item.appendChild(button);
    return item;
}
function renderAccess() {
    const groups = el("access-groups"), users = el("access-users");
    clear(groups);
    clear(users);
    if (!accessDraft) return;
    el("shared-code").checked = accessDraft.sharedCode;
    const printers = accessDraft.printers.map(name => [name, name]);
    accessDraft.groups.forEach((group, index) => {
        const item = accessItem(() => {
            accessDraft.groups.splice(index, 1);
            accessDraft.users.forEach(user => { user.groupIds = user.groupIds.filter(id => id !== group.id); });
            renderAccess();
        });
        const name = accessField("组名", group.name, 50, false, value => { group.name = value; });
        name.addEventListener("change", () => {
            Array.from(users.querySelectorAll("[data-group]")).filter(label => label.dataset.group === group.id)
                .forEach(label => { label.textContent = group.name || "未命名组"; });
        });
        item.appendChild(name);
        item.appendChild(accessChoices("允许的打印机", printers, group.printers, values => { group.printers = values; }));
        groups.appendChild(item);
    });
    accessDraft.users.forEach((user, index) => {
        const item = accessItem(() => {
            accessDraft.users.splice(index, 1);
            renderAccess();
        });
        item.appendChild(accessField("账号名", user.name, 32, false, value => { user.name = value; }));
        const code = accessField(user.id ? "新访问码（留空保留）" : "访问码", user.code, 128, true, value => { user.code = value; });
        code.querySelector("input").required = !user.id;
        item.appendChild(code);
        item.appendChild(accessCheck("启用账号", user.enabled, value => { user.enabled = value; }));
        const fields = node("fieldset");
        fields.appendChild(node("legend", "所属用户组"));
        if (!accessDraft.groups.length) fields.appendChild(node("small", "请先添加用户组。"));
        accessDraft.groups.forEach(group => {
            const label = accessCheck(group.name || "未命名组", user.groupIds.includes(group.id), checked => {
                user.groupIds = checked ? user.groupIds.concat(group.id) : user.groupIds.filter(id => id !== group.id);
            });
            label.querySelector("span").dataset.group = group.id;
            fields.appendChild(label);
        });
        item.appendChild(fields);
        users.appendChild(item);
    });
}
async function openAccess() {
    const dialog = el("access-dialog");
    closeDialog(el("settings-dialog"));
    el("access-fields").disabled = true;
    el("access-status").textContent = "正在读取用户与权限…";
    openDialog(dialog);
    try {
        const draft = await api("/api/access");
        if (!dialog.open) return;
        accessDraft = draft;
        renderAccess();
        el("access-fields").disabled = false;
        el("access-status").textContent = "";
    } catch (error) { el("access-status").textContent = error.message; }
}
el("manage-access").addEventListener("click", openAccess);
el("access-dialog").addEventListener("close", () => {
    accessDraft = null;
    renderAccess();
});
el("shared-code").addEventListener("change", event => { accessDraft.sharedCode = event.target.checked; });
el("add-group").addEventListener("click", () => {
    const id = Array.from(crypto.getRandomValues(new Uint8Array(16)), x => x.toString(16).padStart(2, "0")).join("");
    accessDraft.groups.push({ id, name: "", printers: [] });
    renderAccess();
    el("access-groups").lastElementChild.querySelector("input").focus();
});
el("add-user").addEventListener("click", () => {
    accessDraft.users.push({ name: "", code: "", enabled: true, groupIds: [] });
    renderAccess();
    el("access-users").lastElementChild.querySelector("input").focus();
});
el("access-form").addEventListener("submit", async event => {
    event.preventDefault();
    if (!accessDraft) return;
    const fields = el("access-fields");
    fields.disabled = true;
    el("access-status").textContent = "正在保存…";
    try {
        await api("/api/access", accessDraft);
        closeDialog(el("access-dialog"));
    } catch (error) { el("access-status").textContent = error.message; }
    finally { fields.disabled = false; }
});
el("login-form").addEventListener("submit", async event => {
    event.preventDefault();
    el("login-error").textContent = "";
    const button = event.currentTarget.querySelector("button");
    button.disabled = true;
    try { await api("/api/login", { username: el("username").value, code: el("code").value }); await initialize(); }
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
        if (el("pages").disabled) options.pages = "";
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
el("repair-printer").addEventListener("change", event => {
    el("repair-button").disabled = !event.target.value;
    el("repair-status").textContent = "";
});
el("repair-button").addEventListener("click", async () => {
    const select = el("repair-printer");
    const printer = select.value;
    const button = el("repair-button");
    const status = el("repair-status");
    if (!printer || !window.confirm("将「" + printer + "」设为打印主机的 Windows 默认打印机？")) return;
    select.disabled = button.disabled = true;
    status.textContent = "正在更新默认打印机…";
    try {
        const result = await api("/api/printers/set-default", { printer });
        status.textContent = "已将「" + result.printer + "」设为默认打印机。请重试原操作。";
    } catch (error) {
        status.textContent = error.message;
    } finally {
        select.disabled = select.options.length <= 1;
        button.disabled = !select.value;
    }
});
el("settings-form").addEventListener("submit", async event => {
    event.preventDefault();
    const button = el("save-settings");
    button.disabled = true;
    el("settings-status").textContent = "正在保存并检测 IPP 地址…";
    try {
        const ippUris = Object.create(null);
        el("installed").querySelectorAll("[data-ipp-printer]").forEach(input => {
            if (input.value.trim()) ippUris[input.dataset.ippPrinter] = input.value.trim();
        });
        await api("/api/settings", {
            paused: el("paused").checked,
            maxMB: Number(el("max-mb").value),
            printers: Array.from(el("installed").querySelectorAll(":checked"), box => box.value),
            ippUris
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
el("file-mode").addEventListener("click", () => { state.textMode = false; showDraft(); });
el("text-mode").addEventListener("click", () => {
    state.textMode = true;
    showDraft();
    el("print-text").focus();
});
el("text-form").addEventListener("submit", event => {
    event.preventDefault();
    const text = el("print-text").value;
    prepareDraft(() => api("/api/text", { text }), "正在排版并生成预览…");
});
el("preview-prev").addEventListener("click", () => { state.previewPage--; showDraft(); });
el("preview-next").addEventListener("click", () => { state.previewPage++; showDraft(); });
el("image").addEventListener("error", () => {
    if (state.draft) {
        el("preview-status").textContent = "此页预览加载失败，请稍后重新打开。";
        el("preview-status").hidden = false;
    }
});
el("change").addEventListener("click", () => {
    if (!state.sending) {
        state.draft = null;
        showDraft();
        if (state.textMode) el("print-text").focus();
        else el("file").click();
    }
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
