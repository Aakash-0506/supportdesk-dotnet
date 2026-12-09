const el = (id) => document.getElementById(id);
const loginForm = el('login-form');
const createForm = el('create-form');
const screenshotInput = el('ticket-evidence');
const editForm = el('edit-form');
const detailDialog = el('detail-dialog');
const state = { user: null, page: 1, detail: null, saving: false, dirty: false };
const filters = { q: '', status: '', priority: '' };
let listRequest = 0;
let detailRequest = 0;
const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });

function label(value) {
    return value === 'InProgress' ? 'In progress' : value;
}

function textElement(tag, value, className = '') {
    const node = document.createElement(tag);
    node.textContent = value;
    if (className) node.className = className;
    return node;
}

function badge(value) {
    return textElement('span', label(value), `pill ${value.toLowerCase()}`);
}

function message(id, value = '') {
    el(id).textContent = value;
    el(id).hidden = !value;
}

async function api(path, method = 'GET', body, formToken) {
    const options = { method, cache: 'no-store' };
    if (body instanceof FormData) {
        options.headers = { 'X-CSRF-Token': formToken };
        options.body = body;
    } else if (body !== undefined) {
        options.headers = { 'Content-Type': 'application/json' };
        options.body = JSON.stringify(body);
    }
    const response = await fetch(`/api${path}`, options);
    if (!response.ok) {
        const problem = await response.json().catch(() => null);
        const validation = problem?.errors && Object.values(problem.errors).flat().join(' ');
        const title = response.status === 413 ? 'The upload is too large. Choose smaller screenshots.' : problem?.title;
        const error = new Error(validation || title || `Request failed (${response.status}).`);
        error.status = response.status;
        throw error;
    }
    return response.status === 204 ? null : response.json();
}

async function login(email, password) {
    message('login-message');
    const controls = el('login').querySelectorAll('button');
    controls.forEach(button => { button.disabled = true; });
    try {
        const session = await api('/session', 'POST', { email, password });
        loginForm.reset();
        await openWorkspace(session);
    } catch (error) {
        message('login-message', error.message);
    } finally {
        controls.forEach(button => { button.disabled = false; });
    }
}

async function openWorkspace(session) {
    const agents = session.role === 'Agent' ? await api('/tickets/agents') : [];
    state.user = session;
    el('account-name').textContent = session.name;
    el('account-role').textContent = session.role === 'Agent' ? 'Support agent' : 'Employee';
    el('avatar').textContent = session.name.split(' ').map(word => word[0]).join('');
    el('page-heading').textContent = session.role === 'Agent' ? 'Support tickets' : 'My tickets';
    el('page-subtitle').textContent = session.role === 'Agent' ?
        'Triage, assign, and resolve IT requests.' : 'Submit and track your IT requests.';
    el('ticket-list-heading').textContent = session.role === 'Agent' ? 'Ticket queue' : 'Your requests';
    el('assignee').replaceChildren(new Option('Unassigned', ''),
        ...agents.map(agent => new Option(agent.name, agent.id)));
    el('login').hidden = true;
    el('workspace').hidden = false;
    await refreshList();
    startLiveUpdates();
}

async function refreshList() {
    if (!state.user) return;
    const request = ++listRequest;
    const params = new URLSearchParams({ page: state.page });
    for (const [key, value] of Object.entries(filters)) if (value) params.set(key, value);
    try {
        const [result, counts] = await Promise.all([api(`/tickets?${params}`), api('/tickets/counts')]);
        if (request !== listRequest) return;
        const lastPage = Math.max(1, Math.ceil(result.total / result.pageSize));
        if (state.page > lastPage) {
            state.page = lastPage;
            await refreshList();
            return;
        }
        for (const [key, value] of Object.entries(counts)) el(`count-${key}`).textContent = value;
        const rows = result.items.map(renderRow);
        el('ticket-rows').replaceChildren(...rows);
        el('empty-state').hidden = rows.length > 0;
        el('result-count').textContent = `${result.total} ${result.total === 1 ? 'ticket' : 'tickets'}`;
        el('page-number').textContent = `Page ${result.page} of ${lastPage}`;
        el('prev-page').disabled = state.page <= 1;
        el('next-page').disabled = state.page >= lastPage;
        message('page-message');
    } catch (error) {
        if (request === listRequest) message('page-message', error.message);
    }
}

function renderRow(ticket) {
    const row = document.createElement('tr');
    const first = document.createElement('td');
    const button = textElement('button', ticket.title, 'ticket-link');
    button.type = 'button';
    button.addEventListener('click', () => openTicket(ticket.id));
    first.append(button, textElement('span', `#${ticket.id} · ${ticket.category} · ${ticket.employee}`, 'row-meta'));
    row.append(first);
    row.insertCell().append(badge(ticket.status));
    row.insertCell().append(badge(ticket.priority));
    row.insertCell().textContent = ticket.assignee || 'Unassigned';
    row.insertCell().textContent = dateFormat.format(new Date(ticket.updatedAt));
    return row;
}

async function openTicket(id) {
    const request = ++detailRequest;
    try {
        const ticket = await api(`/tickets/${id}`);
        if (request !== detailRequest) return;
        renderDetail(ticket);
        if (!detailDialog.open) detailDialog.showModal();
    } catch (error) {
        if (request !== detailRequest) return;
        message(detailDialog.open ? 'detail-message' : 'page-message', error.message);
    }
}

function renderDetail(ticket) {
    state.detail = ticket;
    state.dirty = false;
    const isAgent = state.user.role === 'Agent';
    el('ticket-label').textContent = `Ticket #${ticket.id}`;
    el('detail-title').textContent = ticket.title;
    el('detail-meta').textContent = `${ticket.employee} · ${dateFormat.format(new Date(ticket.createdAt))} · ${ticket.assignee || 'Unassigned'}`;
    el('detail-description').textContent = ticket.description;
    renderEvidence(ticket);
    el('detail-badges').replaceChildren(badge(ticket.status), badge(ticket.priority), badge(ticket.category));
    el('activity-list').replaceChildren(...ticket.activity.map(entry => {
        const row = textElement('li', `${entry.actor} · ${entry.message}`);
        const time = textElement('time', dateFormat.format(new Date(entry.at)));
        time.dateTime = entry.at;
        row.append(time);
        return row;
    }));
    editForm.hidden = !isAgent;
    el('triage-panel').hidden = !isAgent;
    el('reload-detail').hidden = true;
    message('detail-message');
    if (isAgent) {
        editForm.elements.status.value = ticket.status;
        editForm.elements.priority.value = ticket.priority;
        editForm.elements.category.value = ticket.category;
        editForm.elements.assigneeId.value = ticket.assigneeId ?? '';
        renderTriage(ticket);
    }
}

function renderEvidence(ticket) {
    const evidence = ticket.evidence ?? [];
    el('ticket-evidence-section').hidden = evidence.length === 0;
    el('ticket-evidence-list').replaceChildren(...evidence.map(file => {
        const item = document.createElement('li');
        const link = textElement('a', file.fileName);
        link.href = `/api/tickets/${ticket.id}/evidence/${file.id}`;
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        link.setAttribute('aria-label', `View ${file.fileName} in a new tab`);
        item.append(link, textElement('small', `${Math.max(1, Math.ceil(file.sizeBytes / 1024))} KB`));
        return item;
    }));
}

function renderTriage(ticket) {
    const suggestion = ticket.suggestion;
    el('use-suggestion').hidden = !suggestion;
    el('retry-triage').hidden = ticket.triageStatus !== 'ManualReview' || !state.user.triageEnabled;
    el('triage-badges').replaceChildren();
    if (suggestion) {
        el('triage-title').textContent = suggestion.source === 'Ai' ? 'AI suggestion' : 'Demo suggestion';
        el('triage-description').textContent = suggestion.summary;
        el('triage-badges').append(badge(suggestion.category), badge(suggestion.priority));
        return;
    }
    const pending = ticket.triageStatus === 'Pending';
    el('triage-title').textContent = pending ? 'Triage pending' : 'Manual review';
    el('triage-description').textContent = pending ? 'Waiting for a triage suggestion.' :
        'Set the category and priority below.';
}

function setLive(value, connected = false) {
    el('live-status').textContent = value;
    el('live-status').classList.toggle('is-live', connected);
}

async function startLiveUpdates() {
    if (typeof signalR === 'undefined') {
        setLive('Live updates unavailable');
        return;
    }
    const connection = new signalR.HubConnectionBuilder().withUrl('/hubs/tickets')
        .withAutomaticReconnect([0, 2000, 5000, 10000]).build();
    let refreshTimer;
    let changedDetailId;
    connection.on('TicketChanged', (id) => {
        if (state.detail?.id === id) changedDetailId = id;
        if (refreshTimer) return;
        refreshTimer = setTimeout(() => {
            refreshTimer = undefined;
            const detailId = changedDetailId;
            changedDetailId = undefined;
            refreshList();
            if (!detailId || state.detail?.id !== detailId || !detailDialog.open || state.saving) return;
            if (state.dirty) {
                message('detail-message', 'This ticket has a new update. Reload it before saving your changes.');
                el('reload-detail').hidden = false;
                return;
            }
            openTicket(detailId);
        }, 200);
    });
    connection.onreconnecting(() => setLive('Reconnecting'));
    connection.onreconnected(() => {
        setLive('Live updates', true);
        refreshList();
        if (detailDialog.open && !state.dirty && !state.saving && state.detail) openTicket(state.detail.id);
    });
    connection.onclose(() => setTimeout(connect, 5000));

    async function connect() {
        if (!state.user) return;
        try {
            await connection.start();
            setLive('Live updates', true);
            refreshList();
        } catch {
            setLive('Reconnecting');
            setTimeout(connect, 5000);
        }
    }
    await connect();
}

async function editTicket(path, method, payload) {
    if (state.saving) return;
    state.saving = true;
    const id = state.detail.id;
    editForm.querySelector('button[type="submit"]').disabled = true;
    el('retry-triage').disabled = true;
    try {
        const result = await api(path, method, payload);
        if (detailDialog.open && state.detail?.id === id) {
            renderDetail(result);
            await openTicket(id);
        }
        refreshList();
    } catch (error) {
        if (detailDialog.open && state.detail?.id === id) {
            message('detail-message', error.message);
            el('reload-detail').hidden = error.status !== 409;
        }
    } finally {
        state.saving = false;
        editForm.querySelector('button[type="submit"]').disabled = false;
        el('retry-triage').disabled = false;
    }
}

function applyFilters() {
    filters.q = el('search').value.trim();
    filters.status = el('status-filter').value;
    filters.priority = el('priority-filter').value;
    state.page = 1;
    document.querySelectorAll('.stat').forEach(button => {
        button.setAttribute('aria-pressed', String(button.dataset.status === filters.status));
    });
    refreshList();
}

loginForm.addEventListener('submit', event => {
    event.preventDefault();
    login(loginForm.elements.email.value, loginForm.elements.password.value);
});
document.querySelectorAll('[data-demo]').forEach(button => button.addEventListener('click', () =>
    login(`${button.dataset.demo}@supportdesk.local`, 'SupportDesk!123')));
document.querySelectorAll('[data-close]').forEach(button => button.addEventListener('click', () =>
    el(button.dataset.close).close()));
el('sign-out').addEventListener('click', async () => {
    try { await api('/session', 'DELETE'); }
    catch (error) { if (error.status !== 401) { message('page-message', error.message); return; } }
    state.user = null;
    location.reload();
});
el('filters').addEventListener('submit', event => { event.preventDefault(); applyFilters(); });
el('prev-page').addEventListener('click', () => { state.page--; refreshList(); });
el('next-page').addEventListener('click', () => { state.page++; refreshList(); });
document.querySelectorAll('.stat').forEach(button => button.addEventListener('click', () => {
    el('status-filter').value = button.dataset.status;
    applyFilters();
}));
el('create-open').addEventListener('click', () => {
    createForm.reset();
    updateScreenshotSelection();
    message('create-message');
    el('create-dialog').showModal();
});

function updateScreenshotSelection() {
    const files = [...screenshotInput.files];
    el('selected-evidence').replaceChildren(...files.map(file => textElement('li', file.name)));
    el('selected-evidence').hidden = files.length === 0;
    el('clear-evidence').hidden = files.length === 0;
}

screenshotInput.addEventListener('change', () => {
    updateScreenshotSelection();
    message('create-message');
});
el('clear-evidence').addEventListener('click', () => {
    screenshotInput.value = '';
    updateScreenshotSelection();
    message('create-message');
});

createForm.addEventListener('submit', async event => {
    event.preventDefault();
    const submit = createForm.querySelector('button[type="submit"]');
    submit.disabled = true;
    message('create-message');
    try {
        const files = [...screenshotInput.files];
        if (files.length > 3) throw new Error('Attach at most three screenshots.');
        if (files.some(file => file.size === 0 || file.size > 2 * 1024 * 1024)) {
            throw new Error('Each screenshot must be non-empty and no larger than 2 MB.');
        }
        const form = new FormData(createForm);
        let ticket;
        if (files.length) {
            const { token } = await api('/session/antiforgery');
            ticket = await api('/tickets', 'POST', form, token);
        } else {
            ticket = await api('/tickets', 'POST', { title: form.get('title'), description: form.get('description') });
        }
        el('create-dialog').close();
        await openTicket(ticket.id);
        refreshList();
    } catch (error) {
        message('create-message', error.message);
    } finally {
        submit.disabled = false;
    }
});
editForm.addEventListener('change', () => { state.dirty = true; });
editForm.addEventListener('submit', event => {
    event.preventDefault();
    const input = Object.fromEntries(new FormData(editForm));
    input.revision = state.detail.revision;
    input.assigneeId = input.assigneeId ? Number(input.assigneeId) : null;
    editTicket(`/tickets/${state.detail.id}`, 'PUT', input);
});
el('use-suggestion').addEventListener('click', () => {
    editForm.elements.category.value = state.detail.suggestion.category;
    editForm.elements.priority.value = state.detail.suggestion.priority;
    state.dirty = true;
});
el('retry-triage').addEventListener('click', () =>
    editTicket(`/tickets/${state.detail.id}/triage/retry`, 'POST', { revision: state.detail.revision }));
el('reload-detail').addEventListener('click', () => openTicket(state.detail.id));
detailDialog.addEventListener('close', () => { detailRequest++; state.detail = null; });
api('/session').then(openWorkspace).catch(error => {
    if (error.status !== 401) message('login-message', error.message);
});
