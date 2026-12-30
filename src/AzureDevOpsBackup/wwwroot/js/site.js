(() => {
    "use strict";
    const byId = id => document.getElementById(id);
    const page = new URLSearchParams(location.search).get("page") || "dashboard";
    const results = byId("results"), status = byId("status"), toolbar = byId("toolbar");
    const dialog = byId("editor"), editorForm = byId("editor-form");
    const token = document.querySelector("#antiforgery input").value;
    const formatter = new Intl.DateTimeFormat("zh-TW", { dateStyle: "medium", timeStyle: "medium", timeZone: "Asia/Taipei" });
    const sizeFormatter = new Intl.NumberFormat("zh-TW", { maximumFractionDigits: 2 });
    const terms = {
        Active: "作用中", Disabled: "停用", Missing: "待確認", Deleted: "已刪除", Inaccessible: "無法存取",
        Pending: "等待中", Running: "執行中", Completed: "成功", Failed: "失敗", Timeout: "逾時",
        Interrupted: "中斷", Cancelled: "已取消", Skipped: "略過", Succeeded: "成功", Unknown: "未知",
        Requested: "已提出請求", Rejected: "已拒絕",
        Failure: "單筆失敗通知", Group: "群組失敗通知", Summary: "每日摘要",
        eligible: "符合備份資格", ineligible: "不符合備份資格",
        Open: "彙整中", Grouped: "已納入彙整", Sending: "寄送中",
        NoAdditionalFailures: "無新增失敗", Suppressed: "略過寄送",
        Schedule: "排程", BackupTask: "備份任務", QueueQuarantine: "佇列訊息隔離",
        Missed: "錯過排程", Conflict: "工作衝突", Checked: "已核對", UnsupportedMessage: "不支援的訊息",
        Accepted: "已受理", SendFailed: "寄送失敗", Exists: "可用", NotBackedUp: "未備份",
        Manual: "手動", Scheduled: "排程", Daily: "每日", Inherit: "繼承", Off: "停用",
        All: "全部", Include: "納入名單", Exclude: "排除名單", AbnormalOnly: "僅異常",
        Init: "初始化", Auth: "驗證身分", Clone: "鏡像複製", Bundle: "產製 Bundle", Zip: "產製 ZIP",
        Upload: "上傳", Commit: "發布", Cleanup: "清理"
    };
    const errorDetails = row => row.ErrorDetail
        ? [node("h3", "錯誤詳細資訊", "h6"), node("pre", row.ErrorDetail, "backup-error-detail")]
        : [];
    const statusClass = value => ["Failed", "Timeout", "Interrupted", "SendFailed", "Missing", "Deleted",
        "Missed", "Conflict", "UnsupportedMessage"].includes(value)
        ? "text-danger" : ["Completed", "Succeeded", "Exists", "Accepted"].includes(value) ? "text-success" : "";
    const statusPill = value => value
        ? node("span", render(value), "status-pill " + (value === "Rejected" ? "text-danger" : statusClass(value) || "status-neutral"))
        : value;
    const render = value => {
        if (value === null || value === undefined || value === "") return "—";
        if (typeof value === "boolean") return value ? "是" : "否";
        if (typeof value === "string" && /^\d{4}-\d{2}-\d{2}T/.test(value) && !Number.isNaN(Date.parse(value)))
            return formatter.format(new Date(value));
        if (Array.isArray(value)) return value.map(render).join("、");
        if (typeof value === "object") return Object.entries(value).map(([key, item]) => key + " " + render(item)).join("｜");
        return String(terms[value] || value);
    };
    const titles = { dashboard: "儀表板", organizations: "組織", repositories: "儲存庫",
        tasks: "任務", jobs: "任務", history: "歷程", files: "備份檔案",
        unprotected: "未曾成功備份",
        logs: "系統日誌", audit: "操作稽核", notifications: "通知紀錄", health: "系統健康", settings: "系統設定" };
    const taskView = new URLSearchParams(location.search).get("view");
    const current = page === "projects" ? "repositories" : page === "tasks" && taskView === "runs" ? "jobs"
        : page === "schedules" ? "tasks" : Object.hasOwn(titles, page) ? page : "dashboard";
    const taskPage = ["tasks", "jobs"].includes(current);
    let columns, cursor = "", prior = [], lastCursor, editorAction, busy = false;
    const charts = [];
    byId("page-title").textContent = titles[current];
    byId("backup-format-guide").hidden = current !== "files";
    document.querySelectorAll(".sidebar a").forEach(link => {
        if (link.search === "?page=" + (taskPage ? "tasks" : current)) link.setAttribute("aria-current", "page");
    });
    if (taskPage) {
        const views = byId("task-views");
        views.hidden = false;
        for (const [key, label, url] of [
            ["tasks", "備份任務", "?page=tasks"], ["jobs", "執行工作", "?page=tasks&view=runs"]
        ]) {
            const link = node("a", label);
            link.href = url;
            if (current === key) link.setAttribute("aria-current", "page");
            views.append(link);
        }
    }

    function node(tag, text, className) {
        const element = document.createElement(tag);
        if (text !== undefined) element.textContent = text;
        if (className) element.className = className;
        return element;
    }
    function formatFileSize(bytes) {
        if (!Number.isFinite(bytes) || bytes < 0) return null;
        if (bytes > 0 && bytes < 10) return "< 0.01 KB";

        const units = ["KB", "MB", "GB", "TB", "PB"];
        let size = bytes / 1_000;
        let unit = 0;
        while (size >= 1_000 && unit < units.length - 1) {
            size /= 1_000;
            unit++;
        }
        return sizeFormatter.format(size) + " " + units[unit];
    }
    function button(text, action, primary = false) {
        const element = node("button", text, primary ? "btn btn-sm btn-primary" : "btn btn-sm btn-outline-secondary");
        element.type = "button";
        element.addEventListener("click", async () => {
            try { await action(); }
            catch (error) { status.textContent = error.message; status.className = "text-danger"; }
        });
        return element;
    }
    async function request(path, data) {
        const options = { cache: "no-store" };
        if (data !== undefined) {
            options.method = "POST";
            options.headers = { "Content-Type": "application/json", "X-CSRF-Token": token };
            options.body = JSON.stringify(data);
        }
        const response = await fetch(path, options);
        if (response.status === 401) {
            location.assign("/account/login?ReturnUrl=" + encodeURIComponent(location.pathname + location.search));
            throw new Error("請重新登入。");
        }
        const type = response.headers.get("content-type") || "";
        const body = type.includes("json") ? await response.json() : null;
        if (!response.ok)
            throw new Error((body?.title || "要求無法完成") + " (" + response.status + ") " +
                (body?.code || "") + (body?.traceId ? "｜追蹤 " + body.traceId : ""));
        return body;
    }
    function report(message) {
        status.textContent = message;
        status.className = "text-success";
    }
    function field(label, name, value = "", type = "text", options = null) {
        const container = node("label", label);
        const input = node(options ? "select" : type === "textarea" ? "textarea" : "input", undefined,
            options ? "form-select form-select-sm" : type === "checkbox" ? "form-check-input ms-2" : "form-control form-control-sm");
        input.name = name;
        if (options) {
            for (const option of options) {
                const item = node("option", terms[option] || option || "全部");
                item.value = option;
                input.append(item);
            }
        } else if (type !== "textarea") input.type = type;
        if (type === "checkbox") input.checked = value;
        else input.value = value ?? "";
        container.append(input);
        return container;
    }
    function edit(title, fields, submit, details, submitLabel = "確認") {
        byId("editor-title").textContent = title;
        byId("editor-status").textContent = "";
        const form = byId("editor-fields");
        form.replaceChildren(...fields);
        if (details) form.prepend(node("p", details, "text-body-secondary"));
        form.parentElement.scrollTop = 0;
        editorAction = submit;
        byId("submit-editor").hidden = !submit;
        byId("submit-editor").textContent = submitLabel;
        if (!dialog.open) dialog.showModal();
    }
    byId("close-editor").onclick = () => dialog.close();
    editorForm.addEventListener("submit", async event => {
        event.preventDefault();
        if (!editorAction) return;
        const submit = byId("submit-editor");
        submit.disabled = true;
        try {
            const message = await editorAction(new FormData(editorForm));
            if (message === null) return;
            dialog.close();
            await refresh(true);
            report(message || "已完成。");
        } catch (error) {
            byId("editor-status").textContent = error.message;
        } finally { submit.disabled = false; }
    });

    const names = row => {
        try { return JSON.parse(row.NamesJson || row.SettingsJson || "{}") ?? {}; } catch { return {}; }
    };
    function jobSource(row) {
        const { organization, project, repository } = names(row);
        return [organization, project, repository].filter(Boolean).join(" / ") || row.R || row.partitionKey;
    }
    function jobTask(row) {
        if (row.TaskName) return row.TaskName;
        if (row.RerunOf) return "歷程重跑";
        return row.Trigger === "Scheduled" ? "排程備份" : row.Trigger === "Manual" ? "手動備份" : "來源未記錄";
    }
    function columnValue(row, getter) {
        return typeof getter === "function" ? getter(row) : row[getter];
    }
    function appendValue(container, value) {
        if (value instanceof Node) {
            container.append(value);
            return;
        }
        const tone = statusClass(value);
        if (tone) container.append(node("span", render(value), "status-pill " + tone));
        else container.textContent = render(value);
    }
    function recordDetails(row, headings) {
        const details = node("dl", undefined, "record-details");
        for (const [label, getter] of headings) {
            const field = node("div");
            const value = node("dd");
            appendValue(value, columnValue(row, getter));
            field.append(node("dt", label), value);
            details.append(field);
        }
        return details;
    }
    const table = (rows, headings, actions, label = "資料表", sortHeader) => {
        if (!rows.length) return node("p", "目前沒有符合條件的資料。", "empty-state");
        const wrapper = node("div", undefined, "table-responsive");
        wrapper.tabIndex = 0;
        wrapper.setAttribute("role", "region");
        wrapper.setAttribute("aria-label", label);
        const output = node("table", undefined, "table table-hover data-table");
        const head = node("thead"), header = node("tr");
        for (const [title, getter, sortKey = typeof getter === "string" ? getter : null] of [...headings, ...(actions ? [["操作"]] : [])]) {
            const column = node("th", title);
            column.scope = "col";
            if (sortHeader && sortKey) sortHeader(column, title, sortKey);
            header.append(column);
        }
        head.append(header); output.append(head);
        const body = node("tbody");
        for (const row of rows) {
            const tr = node("tr");
            for (const [heading, getter] of headings) {
                const value = columnValue(row, getter);
                const cell = node("td");
                if (typeof value === "string" && /^\d{4}-\d{2}-\d{2}T/.test(value)) {
                    cell.classList.add("data-timestamp");
                } else if (heading === "批次" || heading === "識別碼" || heading.endsWith(" ID")) {
                    cell.classList.add("data-identifier");
                }
                appendValue(cell, value);
                tr.append(cell);
            }
            if (actions) {
                const cell = node("td"), group = node("div", undefined, "actions");
                group.append(...actions(row)); cell.append(group); tr.append(cell);
            }
            body.append(tr);
        }
        output.append(body); wrapper.append(output);
        return wrapper;
    };

    function pagedDetails(rows, headings, label, initialSort) {
        const section = node("div");
        const pageSize = 10;
        let pageIndex = 0, sortKey = initialSort?.key, direction = initialSort?.direction;
        const compare = new Intl.Collator("zh-Hant", { numeric: true });
        function draw(focusKey) {
            const heading = sortKey ? headings.find(([, getter, key = getter]) => key === sortKey) : null;
            const ordered = heading ? [...rows].sort((a, b) => {
                const left = columnValue(a, heading[1]), right = columnValue(b, heading[1]);
                const order = /^\d{4}-\d{2}-\d{2}T/.test(left) && /^\d{4}-\d{2}-\d{2}T/.test(right)
                    ? Date.parse(left) - Date.parse(right) : compare.compare(
                        left instanceof Node ? left.textContent : render(left), right instanceof Node ? right.textContent : render(right));
                return direction === "desc" ? -order : order;
            }) : rows;
            const navigation = node("div", undefined, "actions my-2");
            const previous = button("上一頁", () => { pageIndex--; draw(); });
            const next = button("下一頁", () => { pageIndex++; draw(); });
            previous.disabled = pageIndex === 0;
            next.disabled = (pageIndex + 1) * pageSize >= rows.length;
            navigation.append(node("span", "共 " + rows.length.toLocaleString("zh-TW") + " 筆 · 第 " + (pageIndex + 1) + " 頁",
                "text-body-secondary"), previous, next);
            const pageRows = ordered.slice(pageIndex * pageSize, (pageIndex + 1) * pageSize);
            section.replaceChildren(navigation, table(pageRows, headings, null, label, (column, title, key) => {
                columnSortControl(column, title, key, key === sortKey, direction, nextDirection => {
                    sortKey = key;
                    direction = nextDirection;
                    pageIndex = 0;
                    draw(key);
                });
            }));
            if (focusKey) section.querySelector('[data-sort-key="' + focusKey + '"]')?.focus();
        }
        draw();
        return section;
    }
    function simpleCommand(label, path, data, question = "") {
        return button(label, () => edit(label, [], async () => {
            const response = await request(path, data || {});
            return response?.result || response?.sourceState || "已完成。";
        }, question));
    }
    const list = value => String(value || "").split(/[\n,;]+/).map(part => part.trim()).filter(Boolean);
    const guid = () => crypto.randomUUID().replaceAll("-", "");
    function taskDuration(milliseconds) {
        if (milliseconds == null) return "尚無紀錄";
        const seconds = Math.ceil(Math.max(0, milliseconds) / 1000);
        const hours = Math.floor(seconds / 3600);
        const minutes = Math.floor(seconds % 3600 / 60);
        return [hours ? hours + " 小時" : "", minutes ? minutes + " 分" : "",
            seconds % 60 || !seconds ? seconds % 60 + " 秒" : ""].filter(Boolean).join(" ");
    }
    const elapsed = row => row.StartedUtc ? Math.max(0, Math.floor(((row.EndedUtc ? Date.parse(row.EndedUtc) : Date.now()) -
        Date.parse(row.StartedUtc)) / 1000)) + " 秒" : "—";

    function editOrganization(row = {}) {
        edit(row.rowKey ? "修改組織" : "新增組織", [
            field("組織網址", "baseUrl", row.BaseUrl || "https://dev.azure.com/", "url"),
            field("啟用組織", "enabled", row.Enabled ?? true, "checkbox")
        ], async form => {
            await request("/api/organizations" + (row.rowKey ? "/" + row.rowKey + "/edit" : ""),
                { baseUrl: form.get("baseUrl"), enabled: form.has("enabled"), etag: row.etag });
        });
        if (row.rowKey) editorForm.elements.baseUrl.readOnly = true;
    }
    function toggleOrganization(row) {
        const enabled = !row.Enabled;
        const label = enabled ? "重新啟用" : "停用";
        return button(label, () => edit(label + "組織", [], async () => {
            await request("/api/organizations/" + row.rowKey + "/edit",
                { baseUrl: row.BaseUrl, enabled, etag: row.etag });
            return enabled ? "已重新啟用組織。" : "已停用組織。";
        }, enabled ? "重新啟用「" + row.Name + "」的同步與備份？"
            : "停用「" + row.Name + "」的同步與新備份？執行中的備份會繼續。"));
    }
    async function backup() {
        const { organizations } = await request("/api/repositories/tree");
        const choices = { Organization: [], Project: [], Repository: [] };
        for (const { organization, projects } of organizations) {
            choices.Organization.push({ value: organization.rowKey, label: organization.Name });
            for (const { project, repositories } of projects) {
                const path = organization.Name + " / " + project.Name;
                choices.Project.push({ value: project.rowKey, label: path });
                for (const repo of repositories)
                    choices.Repository.push({ value: repo.rowKey, label: path + " / " + repo.Name });
            }
        }
        const scope = field("範圍", "scope", "All", "text", ["All", ...Object.keys(choices)]);
        const picker = field("備份來源（可複選）", "ids", "", "text", []);
        const select = picker.lastElementChild;
        select.multiple = true;
        select.size = 6;
        function updatePicker() {
            const kind = scope.lastElementChild.value;
            picker.hidden = kind === "All";
            select.disabled = picker.hidden;
            select.required = !picker.hidden;
            select.replaceChildren(...namedOptions(choices[kind] ?? []));
        }
        scope.addEventListener("change", updatePicker);
        updatePicker();
        edit("建立手動備份", [scope, picker], async form => {
            const selected = form.get("scope"), keys = form.getAll("ids");
            const params = new URLSearchParams({ scope: selected });
            keys.forEach(id => params.append("ids", id));
            const preview = await request("/api/jobs/preview?" + params);
            const requestId = guid();
            edit("確認備份範圍", [pagedDetails([...preview.eligible, ...preview.excluded],
                [["組織", "organization"], ["專案", "project"], ["儲存庫", "repository"], ["符合條件", "eligible"]], "備份範圍")],
                async () => {
                    const response = await request("/api/jobs", { requestId, scope: selected, ids: keys });
                    return "批次 " + response.batchId + "｜建立 " + response.accepted.length + "｜衝突 " +
                        response.conflicts.length + "｜排除 " + response.excluded.length;
                });
            return null;
        });
    }
    async function editTask(task) {
        const { organizations } = await request("/api/repositories/tree");
        const id = task?.id ?? guid();
        const scope = task?.scope ?? { organizations: [], projects: [], repositories: [] };
        const name = field("任務名稱", "name", task?.name ?? "");
        name.lastElementChild.required = true;
        name.lastElementChild.maxLength = 100;
        const time = field("每日執行時間（台灣時間）", "localTime", task?.localTime ?? "", "time");
        time.lastElementChild.required = true;
        const picker = node("fieldset", undefined, "task-picker");
        picker.append(node("legend", "備份範圍"),
            node("p", "勾選組織或專案會涵蓋其下所有符合資格的儲存庫，也包含日後同步進來的儲存庫。", "text-body-secondary"));
        const known = new Set();
        const inputs = [];
        function choice(group, key, label, parents = []) {
            const input = node("input", undefined, "form-check-input");
            input.type = "checkbox";
            input.name = group;
            input.value = key;
            input.checked = scope[group].includes(key);
            input.setAttribute("aria-label", label);
            known.add(group + "/" + key);
            inputs.push({ input, parents });
            return input;
        }
        function branchWithChoice(name, icon, group, key, parents, expanded) {
            const branch = sourceBranch(name, icon, group + "/" + key, new Map([[group + "/" + key, expanded]]));
            const input = choice(group, key, name, parents);
            const row = node("div", undefined, "task-scope-row");
            row.append(input, branch);
            return { row, input, branch };
        }
        for (const { organization, projects } of organizations) {
            const org = branchWithChoice(organization.Name, "diagram-3", "organizations", organization.rowKey, [], true);
            const orgChildren = node("div", undefined, "source-children");
            for (const { project, repositories } of projects) {
                const expanded = scope.projects.includes(project.rowKey) || repositories.some(repo => scope.repositories.includes(repo.rowKey));
                const proj = branchWithChoice(project.Name, "folder2", "projects", project.rowKey, [org.input], expanded);
                const projectChildren = node("div", undefined, "source-children");
                for (const repo of repositories) {
                    const label = node("label", undefined, repo.eligible ? "task-scope-leaf" : "task-scope-leaf task-scope-ineligible");
                    label.append(choice("repositories", repo.rowKey, repo.Name, [org.input, proj.input]),
                        node("span", repo.Name + (repo.eligible ? "" : "（未符合備份資格）")));
                    projectChildren.append(label);
                }
                if (!repositories.length) projectChildren.append(node("p", "沒有已同步的儲存庫。", "source-empty"));
                proj.branch.append(projectChildren);
                orgChildren.append(proj.row);
            }
            if (!projects.length) orgChildren.append(node("p", "沒有已同步的專案。", "source-empty"));
            org.branch.append(orgChildren);
            picker.append(org.row);
        }
        for (const group of Object.keys(scope)) {
            for (const key of scope[group]) {
                if (known.has(group + "/" + key)) continue;
                const label = node("label", undefined, "task-scope-leaf task-scope-ineligible");
                label.append(choice(group, key, "來源已不在同步清單 " + key), node("span", "來源已不在同步清單（" + key + "）"));
                picker.append(label);
            }
        }
        if (!inputs.length) picker.append(node("p", "請先到組織頁同步備份來源。", "source-empty"));
        function updateCoverage() {
            for (const { input, parents } of inputs) {
                const inherited = parents.some(parent => parent.checked);
                input.disabled = inherited;
                input.indeterminate = inherited && !input.checked;
            }
        }
        picker.addEventListener("change", updateCoverage);
        updateCoverage();
        edit(task ? "編輯備份任務" : "新增備份任務", [
            name, time, field("啟用任務", "enabled", task?.enabled ?? true, "checkbox"), picker
        ], async form => {
            const selected = Object.fromEntries(Object.keys(scope).map(group => [group, form.getAll(group).sort()]));
            const count = Object.values(selected).reduce((total, keys) => total + keys.length, 0);
            if (!count || count > 350) throw new Error("請勾選 1 至 350 個備份範圍。");
            await request("/api/tasks/" + id, {
                name: form.get("name"), localTime: form.get("localTime"), enabled: form.has("enabled"),
                scope: selected, etag: task?.etag
            });
            return task ? "已更新備份任務。" : "已新增備份任務。";
        });
    }
    function confirmDeletion(row) {
        edit("確認來源已刪除", [field("刪除證據或確認原因", "reason", "", "textarea")], async form => {
            const reason = String(form.get("reason")).trim();
            if (!reason) throw new Error("請輸入確認原因。");
            edit("再次確認來源刪除", [], async () => {
                await request("/api/repositories/" + row.rowKey + "/confirm-deletion",
                    { projectId: row.partitionKey, etag: row.etag, confirmed: true, reason });
                return "已確認來源刪除，並從儲存庫及未曾成功備份清單移除。";
            }, "確認來源「" + row.Name + "」已刪除後，系統會取消尚未結束的備份工作，並從儲存庫、未曾成功備份清單及儲存庫統計中移除。既有備份依儲存帳戶的生命週期政策處理。");
            return null;
        }, row.Name);
    }
    function runTaskButton(task) {
        let requestId = guid();
        const run = button("立即備份", async () => {
            run.disabled = true;
            try {
                const result = await request("/api/tasks/" + task.id + "/run", { requestId });
                requestId = guid();
                const { accepted, conflicts, excluded } = result;
                const message = task.name + "｜已排入 " + accepted.length + " 筆｜已有工作 " + conflicts.length +
                    " 筆｜不符合資格 " + excluded.length + " 筆";
                if (accepted.length) report(message);
                else {
                    status.textContent = message;
                    status.className = "text-body-secondary";
                }
                if (accepted.length) {
                    const link = node("a", "查看此批工作");
                    link.href = "?page=tasks&view=runs&batchId=" + encodeURIComponent(result.batchId);
                    status.append("　", link);
                }
            } finally {
                run.disabled = false;
            }
        }, true);
        return run;
    }
    function showJobDetails(title, data) {
        const events = [["時間", "EventUtc"], ["階段", "Phase"], ["訊息", "Message"]];
        edit(title, [
            recordDetails(data, config.jobs.columns), ...errorDetails(data),
            node("h3", "工作事件", "detail-section-title"),
            data.details.length ? pagedDetails(data.details, events, "工作事件") :
                node("p", "沒有可顯示的工作事件。", "empty-state")
        ]);
    }
    const sourceStatus = state => state === "Missing" ? "來源已找不到" : render(state || "Unknown");

    function eligibilityDescriptions(codes, projectState, repositoryState) {
        const descriptions = {
            OrganizationDisabled: "組織未啟用",
            ProjectDisabled: "專案未啟用",
            ProjectSourceInactive: "專案來源狀態：" + sourceStatus(projectState),
            RepositorySourceInactive: "儲存庫來源狀態：" + sourceStatus(repositoryState),
            NotIncluded: "儲存庫未列入專案的納入名單",
            Excluded: "儲存庫列在專案的排除名單",
            SelectionUnknown: "無法確認專案選取政策或名單設定"
        };
        return (codes ?? []).map(code => descriptions[code]).filter(Boolean);
    }

    const config = {
        unprotected: { columns: [["組織", "organization"], ["專案", "project"], ["儲存庫", "repository"],
            ["原因", "reason"]] },
        tasks: { columns: [["任務名稱", "name"], ["備份範圍", row =>
            `${row.scope.organizations.length} 個組織、${row.scope.projects.length} 個專案、${row.scope.repositories.length} 個儲存庫`, "scope"],
            ["每日時間（台灣）", "localTime"], ["啟用排程", "enabled"], ["下次執行", "nextDueUtc"],
            ["上次執行耗時", row => taskDuration(row.lastDurationMs), "lastDurationMs"]],
            actions: row => [
                runTaskButton(row),
                button("編輯任務", () => editTask(row)),
                button("刪除", () => edit("刪除備份任務", [], async () => {
                    await request("/api/tasks/" + row.id + "/delete", { etag: row.etag });
                    return "已刪除備份任務。";
                }, "刪除「" + row.name + "」後，這個任務將停止排程。已建立的工作與備份紀錄會保留。", "確認刪除"))
            ] },
        organizations: { columns: [["名稱", "Name"], ["網址", "BaseUrl"], ["啟用", "Enabled"], ["同步狀態", "SyncState"],
            ["最後同步", "LastSyncUtc"], ["錯誤", "ErrorCode"]], actions: row => [
                button("修改", () => editOrganization(row)), simpleCommand("測試連線", "/api/organizations/" + row.rowKey + "/test"),
                ...(row.Enabled ? [simpleCommand("同步專案與儲存庫", "/api/organizations/" + row.rowKey + "/sync", {}, row.Name)] : []),
                toggleOrganization(row),
                simpleCommand("刪除", "/api/organizations/" + row.rowKey + "/delete", { etag: row.etag, confirmed: true },
                    "從備份系統移除「" + row.Name + "」？執行中的備份會繼續，既有備份檔案與歷程會保留。")
            ] },
        repositories: { columns: [["識別碼", "rowKey"], ["來源 ID", "SourceRepoId"], ["預設分支", "DefaultRef"],
            ["符合備份資格", "eligible"], ["來源", row => sourceStatus(row.SourceState)], ["最後成功", "LastSuccessUtc"]] },
        jobs: { columns: [["備份任務", jobTask, "task"], ["備份來源（組織 / 專案 / 儲存庫）", jobSource, "source"],
            ["狀態", "Status"], ["階段", "Phase"], ["開始", "StartedUtc"], ["結束", "EndedUtc"], ["耗時", elapsed, "elapsed"],
            ["觸發者", "RequestedBy"], ["批次", "BatchId"],
            ["錯誤", "ErrorCode"]], actions: row => [button("明細", async () => {
                const data = await request("/api/jobs/" + row.rowKey.slice(4) + "?repoKey=" + row.partitionKey);
                showJobDetails("工作明細", data);
            }),
                simpleCommand("取消", "/api/jobs/" + row.rowKey.slice(4) + "/cancel", { repoKey: row.partitionKey, requestId: guid() })
            ] },
        history: { columns: [["儲存庫", row => names(row).repository, "repository"], ["專案", row => names(row).project, "project"],
            ["狀態", row => statusPill(row.Status), "status"], ["觸發", "Trigger", "trigger"],
            ["結束", "EndedUtc", "ended"], ["錯誤", "ErrorCode", "error"]],
            actions: row => [button("明細", async () => {
                const params = new URLSearchParams({ endedUtc: row.EndedUtc });
                const data = await request("/api/history/" + row.JobId + "?" + params);
                showJobDetails("歷程明細", data);
            }),
                simpleCommand("重跑", "/api/jobs/" + row.JobId + "/rerun", { repoKey: row.R, requestId: guid() }),
                button("刪除", () => edit("刪除備份歷程", [], async () => {
                    await request("/api/history/" + row.JobId + "/delete", { endedUtc: row.EndedUtc });
                    return "已刪除備份歷程。";
                }, "確認刪除「" + (names(row).repository || "此儲存庫") + "」於 " + render(row.EndedUtc) +
                    " 結束的備份歷程？備份檔案會保留。", "確認刪除"))] },
        files: { columns: [["儲存庫", row => names(row).repository, "repository"], ["建立時間", "CreatedUtc"],
            ["Bundle 容量", row => formatFileSize(row.BundleBytes), "BundleBytes"], ["Bundle", "BundleExistsState"],
            ["ZIP 容量", row => formatFileSize(row.ZipBytes), "ZipBytes"], ["ZIP", "ZipExistsState"]],
            actions: row => ["bundle", "zip"].filter(kind => row[kind === "zip" ? "ZipExistsState" : "BundleExistsState"] !== "NotBackedUp").map(kind => button(kind === "zip" ? "下載 ZIP" : "下載 Bundle", async () => {
                const response = await request("/api/files/" + row.rowKey + "/sas", { kind, repoKey: row.partitionKey.slice(6) });
                const link = node("a", "開啟下載連結（有效至 " + render(response.expiresUtc) + "）", "btn btn-primary");
                link.href = response.url; link.target = "_blank"; link.rel = "noopener noreferrer";
                edit("短效下載連結", [link]);
            })) },
        logs: { columns: [["時間", "EventUtc"], ["事件", "Action"], ["資源", "Resource"],
            ["結果", row => statusPill(row.Result), "Result"], ["關聯 ID", "CorrelationId"]] },
        audit: { columns: [["時間", "EventUtc"], ["帳戶", "UserName"], ["來源 IP", "IPAddress"], ["操作", "Action"],
            ["資源", "Resource"], ["結果", row => statusPill(row.Result), "Result"], ["關聯 ID", "CorrelationId"]] },
        notifications: { columns: [["時間", "WindowStartUtc"], ["類型", "Kind"], ["狀態", row => statusPill(row.State), "State"],
            ["件數", "Count"], ["供應商編號", "ProviderId"]] }
    };

    function sourceBranch(name, iconName, key, expanded, count) {
        const branch = node("details", undefined, "source-branch");
        branch.dataset.sourceKey = key;
        branch.open = expanded.get(key) ?? key.startsWith("org/");
        const summary = node("summary", undefined, "source-summary");
        const icon = node("i", undefined, "bi bi-" + iconName);
        icon.setAttribute("aria-hidden", "true");
        summary.append(icon, node("span", name));
        if (count) summary.append(node("span", count, "source-count"));
        branch.append(summary);
        return branch;
    }
    function repositoryTree(organizations, expanded, eligibility) {
        const filtered = eligibility === "eligible" || eligibility === "ineligible";
        const visible = filtered ? organizations.map(({ organization, projects }) => ({
            organization,
            projects: projects.map(({ project, repositories }) => ({
                project, repositories: repositories.filter(repo => repo.eligible === (eligibility === "eligible"))
            })).filter(({ repositories }) => repositories.length > 0)
        })).filter(({ projects }) => projects.length > 0) : organizations;
        if (!visible.length) return node("p", filtered ? "沒有符合此篩選條件的儲存庫。" : "請先到組織頁新增組織並同步。", "empty-state");

        const tree = node("div", undefined, "source-tree");
        const byName = (a, b) => a.Name.localeCompare(b.Name, "zh-Hant", { numeric: true });
        if (filtered) {
            const count = visible.flatMap(item => item.projects).reduce((total, item) => total + item.repositories.length, 0);
            tree.append(node("p", "共 " + count.toLocaleString("zh-TW") + " 個儲存庫", "text-body-secondary mb-1"));
        }
        for (const { organization, projects } of visible.sort((a, b) => byName(a.organization, b.organization))) {
            const org = sourceBranch(organization.Name, "diagram-3", "org/" + organization.rowKey,
                expanded, projects.length + " 個專案");
            if (filtered) org.open = true;
            const orgChildren = node("div", undefined, "source-children");
            if (!projects.length) orgChildren.append(node("p", "沒有已同步的專案。", "source-empty"));
            for (const { project, repositories } of projects.sort((a, b) => byName(a.project, b.project))) {
                const branch = sourceBranch(project.Name, "folder2", "project/" + project.rowKey,
                    expanded, repositories.length + " 個儲存庫");
                if (filtered) branch.open = true;
                const children = node("div", undefined, "source-children");
                if (!repositories.length) children.append(node("p", "沒有已同步的儲存庫。", "source-empty"));
                for (const repo of repositories.sort(byName)) {
                    const leaf = sourceBranch(repo.Name, "git", "repo/" + repo.rowKey, expanded,
                        repo.eligible ? "符合備份資格" : "未符合備份資格");
                    if (!repo.eligible) {
                        leaf.classList.add("source-ineligible");
                        const reasons = eligibilityDescriptions(repo.ineligibilityReasons, project.SourceState, repo.SourceState);
                        leaf.firstElementChild.append(node("span",
                            reasons.length ? reasons.join("；") : "目前無法取得資格原因", "source-reasons"));
                    }
                    const details = node("div", undefined, "source-repo-details");
                    details.append(recordDetails(repo, config.repositories.columns));
                    if (repo.SourceState === "Missing")
                        details.append(button("確認刪除", () => confirmDeletion(repo)));
                    leaf.append(details);
                    children.append(leaf);
                }
                branch.append(children);
                orgChildren.append(branch);
            }
            org.append(orgChildren);
            tree.append(org);
        }
        return tree;
    }

    const filters = byId("filters");
    const pageGuides = {
        organizations: ["管理要備份的 Azure DevOps 組織與來源同步。", [
            ["新增與連線", "輸入組織網址後，可測試服務是否能連線到 Azure DevOps。"],
            ["同步專案與儲存庫", "擷取來源清單。同步後可到「儲存庫」查看備份資格。"],
            ["停用組織", "暫停同步及建立新的備份工作，已在執行的工作會繼續。"]
        ]],
        repositories: ["以組織、專案和儲存庫三層檢視已同步的備份來源。", [
            ["備份資格", "篩選符合或不符合資格的儲存庫。套用後會展開相關組織與專案，資格不符時會顯示原因。"],
            ["來源已找不到", "表示完整同步時未找到該來源。確認 Azure DevOps 端確實已刪除之後，再使用「確認刪除」。"]
        ]],
        tasks: ["建立和管理每日備份排程，時間以台灣時間為準。上次執行耗時包含最近一批已結束工作的排隊時間，供等待時間參考；實際耗時會隨備份範圍與系統負載改變。", [
            ["備份範圍", "可按名稱選擇組織、專案或儲存庫。選擇組織或專案會涵蓋其下符合資格的儲存庫。"],
            ["立即執行", "可手動執行已建立的任務，並切換到「執行工作」查看進度。"]
        ]],
        jobs: ["查看目前等待中或執行中的備份工作。", [
            ["工作進度", "在頁面開啟且未進行操作時，清單會定期更新。開啟「明細」可查看工作階段與事件。"],
            ["手動備份", "選擇備份範圍並核對預覽後，可建立一批工作。已結束的工作請到「歷程」查看。"]
        ]],
        history: ["查詢已結束的備份工作，預設顯示台灣時間的今天與前六天。", [
            ["篩選與匯出", "可依來源、日期、狀態等條件查詢。匯出 CSV 會使用已套用的篩選條件。"],
            ["明細、重跑和刪除", "明細可查看工作事件與錯誤。重跑會建立新工作，刪除歷程會保留備份檔案。"]
        ]],
        files: ["按組織、專案或儲存庫查找備份檔案，並查看容量與檔案狀態。", [
            ["檔案格式", "Bundle 用於還原 Git 儲存庫與版本歷程，ZIP 用於取回各分支的檔案快照。"],
            ["下載", "點選下載後會產生有時效的連結。連結到期後，可回到本頁重新產生。"]
        ]],
        unprotected: ["列出目前沒有任何成功備份紀錄的儲存庫。", [
            ["篩選範圍", "可指定組織、專案或單一儲存庫。"],
            ["原因", "顯示目前的備份資格、來源同步確認的空庫資訊，或最近一次備份工作的結果。"]
        ]],
        logs: ["系統日誌記錄排程與備份佇列的背景異常。「時間」欄顯示系統記錄事件的時間。", [
            ["錯過排程", "系統檢查時已超過設定的補執行時數，因此這次備份不會補跑。"],
            ["工作衝突", "排程要建立備份工作時，同一個儲存庫已有等待中或執行中的工作。"],
            ["不支援的訊息", "備份佇列收到格式、版本或必要欄位不符的訊息，系統無法處理。"]
        ], "單次備份結果請看「歷程」。管理員登入或變更設定的紀錄請看「操作稽核」。"],
        audit: ["追查管理員的登入、設定變更及備份管理操作。", [
            ["操作紀錄", "可查看時間、帳戶、來源 IP 與操作結果，並按事件或結果篩選。"],
            ["已提出請求", "表示系統已記錄該次操作的請求。可比對同一關聯 ID 下的後續結果。"]
        ]],
        notifications: ["查看單筆失敗通知、群組失敗通知和每日摘要的處理狀態。", [
            ["已受理", "表示 SendGrid 已接受寄送請求。"],
            ["無新增失敗", "表示彙整期間沒有其他同類失敗，因此未另寄彙整通知。"]
        ]],
        health: ["查看備份系統的基礎服務、組織同步和背景服務回報。", [
            ["基礎服務", "查看 Web、儲存、佇列及工作目錄的檢查狀態，也可確認 Git 版本與最近一次寄送結果。"],
            ["背景服務與組織同步", "可依最後心跳及最後同步時間，判斷畫面上的狀態是何時回報的。"]
        ]],
        settings: ["管理全站共用的備份、維護及通知設定。", [
            ["一般設定", "可調整備份併發數、執行逾時、每日維護時間及紀錄保留天數。各參數的用途列在表格中。"],
            ["通知設定", "可設定收件者、每日摘要及失敗通知彙整。寄送測試信前可確認收件人。"]
        ]]
    };
    const pageGuide = pageGuides[current];
    if (pageGuide) {
        const [intro, topics, note] = pageGuide;
        const guide = node("aside", undefined, "mb-3");
        guide.setAttribute("aria-label", (current === "jobs" ? "執行工作" : titles[current]) + "說明");
        guide.append(node("p", intro, "mb-2"));
        const list = node("ul", undefined, note ? "mb-2" : "mb-0");
        for (const [label, description] of topics) {
            const item = node("li");
            item.append(node("strong", label + "："), description);
            list.append(item);
        }
        guide.append(list);
        if (note) guide.append(node("p", note, "text-body-secondary mb-0"));
        filters.before(guide);
    }
    const sourceChoices = [["組織", "orgKey", [""]], ["專案", "projectId", [""]], ["儲存庫", "repoKey", [""]]];
    const choices = {
        repositories: [["備份資格", "eligibility", ["", "eligible", "ineligible"]]],
        files: sourceChoices, unprotected: sourceChoices,
        jobs: [["工作狀態", "status", ["", "Pending", "Running"]],
            ["備份批次", "batchId", [""]]],
        history: [...sourceChoices,
            ["起始時間（預設近七天）", "fromUtc"], ["截止時間", "toUtc"], ["關鍵字", "keyword"],
            ["狀態", "status", ["", "Completed", "Failed", "Timeout", "Interrupted", "Cancelled", "Skipped"]],
            ["觸發", "trigger", ["", "Manual", "Scheduled"]]],
        logs: [["關聯工作或事件", "jobId", [""]], ["事件", "action", [""]], ["結果", "result", [""]]],
        audit: [["事件", "action", [""]], ["結果", "result", [""]]],
        notifications: [["類型", "action", [""]], ["狀態", "result", [""]]]
    };
    for (const [label, name, options] of choices[current] || []) {
        const initial = current === "jobs" && name === "batchId" ? new URLSearchParams(location.search).get(name) ?? "" : "";
        const input = field(label, name, "", name.endsWith("Utc") ? "datetime-local" : "text", options);
        if (initial) {
            const select = input.lastElementChild;
            select.append(new Option("連結指定的備份批次", initial, false, true));
        }
        filters.append(input);
    }
    const listDefaults = {
        organizations: ["Name", "asc"],
        tasks: ["name", "asc"], jobs: [null, "desc"], history: ["ended", "desc"],
        files: ["CreatedUtc", "desc"], unprotected: ["organization", "asc"],
        logs: ["EventUtc", "desc"], audit: ["EventUtc", "desc"], notifications: ["WindowStartUtc", "desc"]
    };
    const listDefaultsForPage = listDefaults[current];
    let appliedFilters = new URLSearchParams();
    let listSort = null;
    const pagination = byId("pagination");
    const sourcesInList = current === "files" || current === "unprotected";
    const sourceSelects = sourcesInList || current === "history" ? setupSourceSelects() : null;
    const loadSources = sourceSelects ? setupSynchronizedSources(sourceSelects) : null;
    if (listDefaultsForPage) {
        pagination.classList.replace("mt-3", "my-3");
        results.before(pagination);
        appliedFilters = readFilters();
    }
    if (filters.children.length > 0) {
        const submit = node("button", "套用篩選", "btn btn-sm btn-outline-secondary");
        filters.append(submit, button("重設篩選", () => {
            filters.reset();
            sourceSelects?.();
            listSort = null;
            return applyFilters();
        }));
        filters.addEventListener("submit", event => {
            event.preventDefault();
            applyFilters();
        });
    }

    function applyFilters() {
        if (listDefaultsForPage) {
            appliedFilters = readFilters();
        }
        cursor = "";
        prior = [];
        return refresh(true);
    }
    function readFilters() {
        const params = new URLSearchParams();
        new FormData(filters).forEach((value, key) => {
            if (value) params.set(key, key.endsWith("Utc") ?
                new Date(value + ":00+08:00").toISOString() : value);
        });
        return params;
    }

    function namedOptions(options) {
        const labels = options.map(({ value, label, time }) => ({ value,
            text: render(label) + (time ? " / " + render(time) : "") }));
        return labels.sort((a, b) => a.text.localeCompare(b.text, "zh-Hant", { numeric: true }))
            .map(({ value, text }) => new Option(text, value));
    }

    function updateListFilters(optionsByField) {
        for (const [name, rows] of Object.entries(optionsByField ?? {})) {
            const select = filters.elements.namedItem(name);
            if (!select || !rows) continue;
            const previous = select.selectedOptions[0];
            const value = select.value;
            const options = namedOptions(rows);
            if (value && previous && !options.some(option => option.value === value)) options.push(previous);
            select.replaceChildren(new Option("全部", ""), ...options);
            select.value = value;
        }
    }

    function setupSourceSelects() {
        const [organization, project, repository] = ["orgKey", "projectId", "repoKey"]
            .map(name => filters.elements.namedItem(name));
        let sources = [];
        const compare = new Intl.Collator("zh-Hant", { numeric: true });

        function populate(select, rows, key, label, preserveSelection) {
            const value = select.value;
            const previous = select.selectedOptions[0];
            const options = new Map();
            for (const row of rows) {
                const name = label(row);
                if (row[key] && name) options.set(row[key], name);
            }
            if (preserveSelection && value && previous && !options.has(value))
                options.set(value, previous.textContent);
            select.replaceChildren(new Option("全部", ""), ...[...options]
                .sort((a, b) => compare.compare(a[1], b[1]))
                .map(([id, name]) => new Option(name, id)));
            select.value = options.has(value) ? value : "";
        }

        function update(preserveSelection = false) {
            populate(organization, sources, "orgKey", row => row.organization, preserveSelection);
            const projects = sources.filter(row => !organization.value || row.orgKey === organization.value);
            populate(project, projects, "projectId", row => row.project &&
                (organization.value ? row.project : [row.organization, row.project].filter(Boolean).join(" / ")), preserveSelection);
            const repositories = projects.filter(row => !project.value || row.projectId === project.value);
            populate(repository, repositories, "repoKey", row => row.repository && (project.value ? row.repository :
                [organization.value ? null : row.organization, row.project, row.repository].filter(Boolean).join(" / ")), preserveSelection);
        }

        organization.addEventListener("change", () => update());
        project.addEventListener("change", () => update());
        return (rows = sources) => {
            sources = rows;
            update(true);
        };
    }

    function setupSynchronizedSources(updateSources) {
        const message = node("p", "", "text-body-secondary");
        message.hidden = true;
        message.setAttribute("role", "status");
        filters.after(message);
        let loaded = false, loading = false;
        return async () => {
            if (loaded || loading) return;
            loading = true;
            message.textContent = "載入來源選項中…";
            message.hidden = false;
            try {
                const { organizations } = await request("/api/repositories/tree");
                const sources = [];
                for (const { organization, projects } of organizations) {
                    const org = { orgKey: organization.rowKey, organization: organization.Name };
                    sources.push(org);
                    for (const { project, repositories } of projects) {
                        const proj = { ...org, projectId: project.rowKey, project: project.Name };
                        sources.push(proj);
                        for (const repo of repositories)
                            sources.push({ ...proj, repoKey: repo.rowKey, repository: repo.Name });
                    }
                }
                updateSources(sources);
                loaded = true;
                message.hidden = true;
            } catch {
                message.textContent = "無法載入來源選項，請重新套用篩選。";
            } finally {
                loading = false;
            }
        };
    }

    function query() {
        if (!listDefaultsForPage) return readFilters();
        const params = new URLSearchParams(appliedFilters);
        if (listSort) {
            params.set("sort", listSort.key);
            params.set("direction", listSort.direction);
        }
        return params;
    }

    function sortableHeader(column, title, key, params) {
        const sort = params.get("sort");
        const [defaultKey, defaultDirection] = listDefaultsForPage;
        const activeKey = sort ?? defaultKey;
        const direction = sort ? params.get("direction") : defaultDirection;
        columnSortControl(column, title, key, activeKey === key, direction, async nextDirection => {
            listSort = { key, direction: nextDirection };
            cursor = ""; prior = [];
            await refresh(true);
            results.querySelector('[data-sort-key="' + key + '"]')?.focus();
        });
    }

    function columnSortControl(column, title, key, active, direction, onSort) {
        const nextDirection = active && direction === "asc" ? "desc" : "asc";
        if (active) column.setAttribute("aria-sort", direction === "desc" ? "descending" : "ascending");
        const control = node("button", title, "column-sort");
        control.type = "button";
        control.dataset.sortKey = key;
        control.setAttribute("aria-label", title + (nextDirection === "asc" ? "，升冪排序" : "，降冪排序"));
        const indicator = node("span", active ? (direction === "desc" ? "↓" : "↑") : "↕");
        indicator.setAttribute("aria-hidden", "true");
        control.append(indicator);
        control.addEventListener("click", () => onSort(nextDirection));
        column.replaceChildren(control);
    }

    if (current === "organizations") toolbar.append(button("新增組織", () => editOrganization(), true));
    if (current === "tasks") toolbar.append(button("新增備份任務", () => editTask(), true));
    if (current === "jobs")
        toolbar.append(button("手動備份", () => backup(), true));
    if (current === "history") toolbar.append(button("匯出 CSV", () => {
        location.assign("/api/history/export?" + query());
    }));

    function metric(label, value, iconName) {
        const item = node("div", undefined, "metric");
        const header = node("div", undefined, "metric-header");
        const icon = node("i", undefined, "metric-icon bi bi-" + iconName);
        icon.setAttribute("aria-hidden", "true");
        header.append(icon, node("span", label));
        item.append(header, node("strong", render(value)));
        return item;
    }

    function systemHealth(checks) {
        const health = node("div", undefined, "system-health");
        const normal = value => value === "正常"
            ? node("span", value, "status-pill text-success")
            : value === "不可用" ? node("span", value, "status-pill text-danger") : statusPill(value || "Unknown");
        const counters = [
            ["佇列待處理訊息（約）", checks.QueuePending, "inboxes"],
            ["待清理工作", checks.PendingCleanup, "trash3"]
        ];
        const counts = node("div", undefined, "health-counts");
        for (const [label, value, icon] of counters)
            counts.append(metric(label, Number.isFinite(value) ? value.toLocaleString("zh-TW") : "未知", icon));
        health.append(counts);

        const infrastructure = node("section", undefined, "health-panel");
        const gitVersion = typeof checks.Git === "string" && checks.Git.startsWith("git version ")
            ? checks.Git.slice("git version ".length).trim() : "";
        const probes = [
            ["Web 應用程式", checks.Web], ["Blob 備份儲存", checks.Blob], ["Table 資料儲存", checks.Table],
            ["備份佇列", checks.Queue], ["備份工作目錄", checks.Workspace], ["Git", gitVersion ? "正常" : checks.Git, gitVersion],
            ["SendGrid 最近寄送", checks.SendGrid]
        ];
        const serviceRows = probes.map(([service, state, detail]) => ({ service, state, detail }));
        infrastructure.append(node("h2", "基礎服務"), table(serviceRows,
            [["服務", "service"], ["狀態", row => normal(row.state)], ["版本", "detail"]], null, "基礎服務"));
        health.append(infrastructure);

        const serviceNames = {
            DispatchLoop: "工作派送", WorkerLoop: "備份執行", ScheduleLoop: "備份排程",
            MaintenanceLoop: "維護作業", MailLoop: "通知寄送"
        };
        for (const [label, rows, headings, empty] of [
            ["組織同步", checks.Organizations, [["組織", "org"], ["狀態", row => normal(row.state)], ["最後同步", "lastSyncUtc"]], "尚無組織同步資料。"],
            ["背景服務", checks.Services, [["服務", row => serviceNames[row.name] ?? row.name],
                ["上次回報狀態", row => normal(row.state)], ["最後心跳", "lastHeartbeatUtc"]], "尚無背景服務心跳資料。"]
        ]) {
            const panel = node("section", undefined, "health-panel");
            panel.append(node("h2", label), rows?.length ? table(rows, headings, null, label)
                : node("p", rows ? empty : "目前無法取得資料。", "empty-state"));
            health.append(panel);
        }
        results.append(health);
    }
    function chartColors() {
        const styles = getComputedStyle(document.documentElement);
        return {
            text: styles.getPropertyValue("--muted").trim(),
            grid: styles.getPropertyValue("--stroke").trim(),
            series: ["blue", "red", "orange", "purple", "gray", "teal"]
                .map(color => styles.getPropertyValue("--chart-" + color).trim())
        };
    }
    function styleChart(chart, colors) {
        chart.options.plugins.legend.labels.color = colors.text;
        for (const axis of ["x", "y"]) {
            chart.options.scales[axis].ticks.color = colors.text;
            chart.options.scales[axis].grid.color = colors.grid;
        }
        chart.data.datasets.forEach(dataset => {
            dataset.backgroundColor = colors.series[dataset.colorIndex];
        });
        chart.update("none");
    }
    byId("theme").addEventListener("click", () => {
        const colors = chartColors();
        charts.forEach(chart => styleChart(chart, colors));
    });
    function dashboard(data) {
        const toGb = bytes => bytes / 1_000_000_000;
        const tiles = node("div", undefined, "metric-grid"), graph = node("div", undefined, "charts");
        results.append(tiles, graph);
        for (const [label, value, icon] of [
            ["符合備份資格的儲存庫", data.repoEnabled + " / " + data.repoTotal, "git"],
            ["今日成功 / 失敗", data.today.completed + " / " + data.today.failed, "check-circle"],
            ["執行中 / 等待中", data.active + " / " + data.pending, "play-circle"],
            ["未曾成功備份", data.reposWithoutSuccessfulBackup, "exclamation-circle"]
        ]) tiles.append(metric(label, value, icon));
        const colors = chartColors();
        function chart(title, labels, series, minimumStep = 0) {
            const figure = node("figure"), canvas = node("canvas");
            const plot = node("div", undefined, "chart-plot");
            canvas.setAttribute("role", "img");
            canvas.setAttribute("aria-label", title);
            plot.append(canvas);
            figure.append(node("figcaption", title), plot); graph.append(figure);
            const datasets = series.map(({ colorIndex = 0, ...dataset }) => ({
                ...dataset, colorIndex, borderRadius: 3, backgroundColor: colors.series[colorIndex]
            }));
            const intervals = 5;
            const peak = Math.max(0, ...series.flatMap(dataset => dataset.data));
            const interval = Math.max(minimumStep, peak > 0 ? peak / intervals : 1);
            const magnitude = 10 ** Math.floor(Math.log10(interval));
            const step = [1, 2, 5, 10].map(factor => factor * magnitude).find(value => value >= interval);
            charts.push(new Chart(canvas, {
                type: "bar", data: { labels, datasets },
                options: {
                    responsive: true, maintainAspectRatio: false,
                    plugins: {
                        legend: {
                            position: "right",
                            labels: { color: colors.text, usePointStyle: true, boxWidth: 10, boxHeight: 7 }
                        }
                    },
                    scales: {
                        x: {
                            afterFit: axis => { axis.height = 88; },
                            ticks: {
                                color: colors.text, maxRotation: 35,
                                callback(value) {
                                    const label = String(this.getLabelForValue(value) ?? "");
                                    return label.length > 22 ? label.slice(0, 21) + "…" : label;
                                }
                            },
                            grid: { color: colors.grid, display: false }
                        },
                        y: {
                            min: 0, max: step * intervals,
                            ticks: { color: colors.text, count: intervals + 1, autoSkip: false },
                            grid: { color: colors.grid }
                        }
                    }
                }
            }));
        }
        const week = data.trend;
        const weekLabels = week.map(day => day.date);
        chart("近七天備份狀態統計", weekLabels,
            ["Completed", "Failed", "Timeout", "Interrupted", "Cancelled", "Skipped"]
                .map((state, colorIndex) => ({
                    label: terms[state], colorIndex, data: week.map(day => day.statusCounts[state.toLowerCase()])
                }))
                .filter(series => series.data.some(count => count > 0)), 1);
        chart("近七天新增容量", weekLabels,
            [{ label: "容量（GB）", data: week.map(day => toGb(day.bytes)) }]);
        chart("儲存庫備份容量 TOP 10", data.top.map(row => row.repo),
            [{ label: "容量（GB）", data: data.top.map(row => toGb(row.bytes)) }]);
        chart("專案備份容量 TOP 10", data.topProjects.map(row => row.project),
            [{ label: "容量（GB）", data: data.topProjects.map(row => toGb(row.bytes)) }]);
        const sourceColumns = [["儲存庫", "repository"], ["專案", "project"], ["組織", "organization"]];
        const recentFailures = data.recentFailures.map(row => {
            const { repository, project, organization } = names(row);
            return { ...row, repository, project, organization };
        });
        function issueTable(rows, columns, label, initialSort) {
            const output = pagedDetails(rows, [...sourceColumns, ...columns], label, initialSort);
            output.classList.add("dashboard-issue-table");
            return output;
        }
        results.append(node("h2", "近七天失敗"),
            node("p", "列出台灣時間今天與前六天失敗、逾時或中斷的備份工作。逾時表示該次備份超過設定的執行時間上限。", "text-body-secondary"),
            issueTable(recentFailures, [["狀態", row => statusPill(row.Status), "status"], ["結束時間", "EndedUtc"],
                ["觸發", "Trigger"], ["錯誤", "ErrorCode"]], "近七天失敗", { key: "EndedUtc", direction: "desc" }),
            node("h2", "逾期未成功"),
            node("p", "曾經備份成功，但距離上次成功已超過設定的逾期時數。", "text-body-secondary"),
            issueTable(data.staleRepositories, [["狀態", () => node("span", "逾期", "status-pill text-danger"), "status"],
                ["最後成功備份", "lastSuccessUtc"]], "逾期未成功", { key: "lastSuccessUtc", direction: "asc" }));
    }
    const generalLabels = { backupZip: "備份 ZIP", concurrency: "併發數", timeoutMinutes: "逾時分鐘", catchUpHours: "補執行時數",
        sasMinutes: "SAS 分鐘", syncTime: "同步時間", checkTime: "核對時間", purgeTime: "清除時間",
        recordRetentionDays: "紀錄保留天數", staleHours: "逾期時數" };
    const generalDescriptions = { backupZip: "是否產生並上傳 ZIP。關閉可節省時間與空間，仍保留 Bundle 完整備份。下一次工作開始時生效，不影響既有備份。",
        concurrency: "同一時間最多可執行的備份工作數。",
        timeoutMinutes: "單次備份可執行的最長時間。超過此時間會停止工作並記為逾時。",
        catchUpHours: "錯過排定時間後，仍可補執行的時數。超出此範圍會記為錯過排程。",
        sasMinutes: "從產生備份下載連結起算，連結可使用的分鐘數。",
        syncTime: "每日開始同步 Azure DevOps 組織、專案與儲存庫的時間（台灣時間）。",
        checkTime: "每日開始核對備份檔案是否仍存在的時間（台灣時間）。",
        purgeTime: "每日開始清理過期紀錄的時間（台灣時間）。",
        recordRetentionDays: "保留工作、歷程、日誌與通知紀錄的天數，預設 365 天。核對時也會移除超過此期限且兩種備份檔案均已不存在的索引。實體備份檔案依 Azure Blob 生命週期政策保留。",
        staleHours: "距離儲存庫上一次成功備份超過此時數時，儀表板會列為「逾期未成功」。"
    };
    const mailLabels = { to: "收件者 To", cc: "副本 CC", bcc: "密件副本 BCC", summaryMode: "摘要方式",
        summaryTime: "摘要時間", groupMinutes: "彙整分鐘" };
    function settingsEditor(name, payload, path, labels) {
        const fields = Object.entries(payload.settings).map(([key, value]) => {
            const input = field(labels[key] || key, key,
                Array.isArray(value) ? value.join("\n") : typeof value === "boolean" ? String(value) : value, Array.isArray(value) ? "textarea" :
                typeof value === "number" ? "number" : key.endsWith("Time") ? "time" : "text",
                typeof value === "boolean" ? ["true", "false"] : key === "summaryMode" ? ["Daily", "AbnormalOnly", "Off"] : null);
            if (typeof value === "boolean") {
                for (const option of input.querySelectorAll("option"))
                    option.textContent = option.value === "true" ? "開啟" : "關閉";
            }
            if (key === "recordRetentionDays") {
                input.lastElementChild.min = "1";
                input.lastElementChild.required = true;
            }
            return input;
        });
        edit(name, fields, async form => {
            const changed = Object.fromEntries(Object.entries(payload.settings).map(([key, value]) => [key,
                Array.isArray(value) ? list(form.get(key)) : typeof value === "number" ? Number(form.get(key)) : typeof value === "boolean" ? form.get(key) === "true" : form.get(key)]));
            await request(path, { settings: changed, etag: payload.etag });
        });
    }
    async function renderSettings() {
        const [general, mail] = await Promise.all([request("/api/settings/general"), request("/api/settings/mail")]);
        function settingsTable(label, settings, labels, descriptions) {
            const rows = Object.entries(settings).map(([key, value]) => ({ key: labels[key], value: typeof value === "boolean" ? (value ? "開啟" : "關閉") : value, description: descriptions?.[key] }));
            const headings = [["項目", "key"], ["目前值", "value"]];
            if (descriptions) headings.push(["用途說明", "description"]);
            const output = table(rows, headings, null, label);
            output.classList.add("settings-table");
            if (descriptions) output.classList.add("settings-table-explained");
            return output;
        }
        const generalActions = node("div", undefined, "actions mt-2");
        generalActions.append(button("修改一般設定", () => settingsEditor("一般設定", general, "/api/settings/general", generalLabels)));
        const mailActions = node("div", undefined, "actions mt-2");
        mailActions.append(
            button("修改通知設定", () => settingsEditor("通知設定", mail, "/api/settings/mail", mailLabels)),
            button("寄送測試信", () => edit("確認測試收件人", [
                field("To", "to", mail.settings.to.join("\n"), "textarea"),
                field("CC", "cc", mail.settings.cc.join("\n"), "textarea"),
                field("BCC", "bcc", mail.settings.bcc.join("\n"), "textarea")
            ], async form => {
                const response = await request("/api/settings/mail/test",
                    { confirmed: true, to: list(form.get("to")), cc: list(form.get("cc")), bcc: list(form.get("bcc")) });
                return "供應商狀態 " + render(response.state);
            })));
        results.append(node("h2", "一般設定"), settingsTable("一般設定", general.settings, generalLabels, generalDescriptions), generalActions,
            node("h2", "通知設定", "mt-4"), settingsTable("通知設定", mail.settings, mailLabels), mailActions);
    }
    let version = 0;
    async function refresh(force) {
        if (busy && !force) return;
        const id = ++version;
        busy = true;
        if (force) {
            status.className = "text-body-secondary";
            status.textContent = "載入中…";
        }
        try {
            loadSources?.();
            const params = query();
            if (cursor) params.set("cursor", cursor);
            if (current === "jobs") params.set("activeOnly", "true");
            const eligibility = current === "repositories" ? params.get("eligibility") ?? "" : "";
            params.delete("eligibility");
            const endpoint = "/api/" + (current === "repositories" ? "repositories/tree" : current);
            const data = current === "settings" ? null : await request(endpoint + "?" + params);
            if (id !== version) return;
            const scrollLeft = force ? 0 : results.querySelector(".table-responsive")?.scrollLeft ?? 0;
            const expanded = new Map(Array.from(results.querySelectorAll("[data-source-key]"),
                branch => [branch.dataset.sourceKey, branch.open]));
            while (charts.length) charts.pop().destroy();
            results.replaceChildren();
            pagination.replaceChildren();
            if (current === "dashboard") dashboard(data);
            else if (current === "repositories") {
                const previous = results.dataset.eligibility ?? "";
                results.append(repositoryTree(data.organizations, eligibility === previous ? expanded : new Map(), eligibility));
                results.dataset.eligibility = eligibility;
            }
            else if (current === "settings") await renderSettings();
            else if (current === "health") systemHealth(data.checks);
            else {
                columns = config[current].columns;
                updateListFilters(data.filters);
                const sortHeader = listDefaultsForPage ? (column, title, key) => sortableHeader(column, title, key, params) : undefined;
                const list = table(data.items, columns, config[current].actions, titles[current], sortHeader);
                if (current === "unprotected" && !data.items.length)
                    list.textContent = "目前沒有符合條件的儲存庫。";
                if (current === "tasks" && !data.items.length)
                    list.textContent = "尚未建立備份任務。";
                if (current === "jobs" && !data.items.length) {
                    const link = node("a", "查看歷程");
                    link.href = "?page=history";
                    list.replaceChildren("沒有符合條件的等待中或執行中工作。已結束的工作請到", link, "。");
                }
                results.append(list);
                list.scrollLeft = scrollLeft;
                lastCursor = data.nextCursor;
                if (listDefaultsForPage)
                    pagination.append(node("span", "共 " + data.totalCount.toLocaleString("zh-TW") + " 筆 · 第 " +
                        (prior.length + 1) + " 頁", "text-body-secondary"));
                if (prior.length || listDefaultsForPage) {
                    const previous = button("上一頁", () => {
                        cursor = prior.pop(); return refresh(true);
                    });
                    previous.disabled = !prior.length;
                    pagination.append(previous);
                }
                if (lastCursor || listDefaultsForPage) {
                    const next = button("下一頁", () => {
                        prior.push(cursor); cursor = lastCursor; return refresh(true);
                    });
                    next.disabled = !lastCursor;
                    pagination.append(next);
                }
            }
            byId("as-of").textContent = "最後更新 " + render(data?.asOfUtc || new Date().toISOString());
            if (force) status.textContent = "";
        } catch (error) {
            if (id === version) {
                status.className = "text-danger";
                status.textContent = error.message;
            }
        } finally { if (id === version) busy = false; }
    }
    refresh(true);
    if (current === "jobs") {
        dialog.addEventListener("close", () => {
            if (!editorAction) refresh(false);
        });
        const poll = setInterval(() => {
            if (!document.hidden && !dialog.open && !results.contains(document.activeElement) &&
                !filters.contains(document.activeElement) && !pagination.contains(document.activeElement)) refresh(false);
        }, 5000);
        addEventListener("pagehide", () => clearInterval(poll), { once: true });
    }
})();



