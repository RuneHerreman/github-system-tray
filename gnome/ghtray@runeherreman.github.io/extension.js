// GhTray for GNOME Shell 45+: a top-bar item (faces, count, CI dot) with a dropdown that shows who is
// working on what. The GitHub work happens in the `ghtray` helper; this file only draws what it reports.

import GObject from 'gi://GObject';
import St from 'gi://St';
import Clutter from 'gi://Clutter';
import Gio from 'gi://Gio';
import GLib from 'gi://GLib';
import Pango from 'gi://Pango';

import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';
import * as Main from 'resource:///org/gnome/shell/ui/main.js';
import * as PanelMenu from 'resource:///org/gnome/shell/ui/panelMenu.js';
import * as PopupMenu from 'resource:///org/gnome/shell/ui/popupMenu.js';

import {helperPath, ago} from './helper.js';

const MAX_PANEL_FACES = 4;
const MAX_MENU_FACES = 21;
const FACES_PER_ROW = 7;
const MAX_CARD_EXTRAS = 3;
const RESTART_DELAY_SECONDS = 10;

const STATUS_TEXT = {inProgress: 'In progress', inReview: 'In review', blocked: 'Blocked', idle: 'Nothing active'};
const CI_TEXT = {success: 'passing', failure: 'failing', pending: 'running', none: 'no checks'};
const PALETTE = ['#3c3489', '#085041', '#712b13', '#72243e', '#0c447c', '#633806'];

// ---------------------------------------------------------------- small helpers

function label(text, styleClass = null) {
    const l = new St.Label({text, y_align: Clutter.ActorAlign.CENTER});
    if (styleClass)
        l.add_style_class_name(styleClass);
    l.clutter_text.ellipsize = Pango.EllipsizeMode.END;
    return l;
}

function vbox(styleClass = null) {
    const b = new St.BoxLayout({vertical: true, x_expand: true});
    if (styleClass)
        b.add_style_class_name(styleClass);
    return b;
}

function initials(login) {
    const parts = login.split(/[-_.]/).filter(p => p.length > 0);
    if (parts.length >= 2)
        return (parts[0][0] + parts[1][0]).toUpperCase();
    return login.slice(0, 2).toUpperCase();
}

function primaryItem(person) {
    return [...person.items].sort((a, b) => new Date(b.updatedAt) - new Date(a.updatedAt))[0] ?? null;
}

function capitalise(s) {
    return s.length ? s[0].toUpperCase() + s.slice(1) : s;
}

/** "org/repo#146" → "repo #146", or "#146" when the whole view uses one repository. */
function shortRef(item, snapshot) {
    if (item.kind === 'draft')
        return 'draft';
    const repos = new Set();
    for (const p of snapshot.people) {
        for (const i of p.items) {
            if (i.kind !== 'draft')
                repos.add(i.ref.split('#')[0].toLowerCase());
        }
    }
    const number = item.ref.split('#').pop();
    return repos.size <= 1 ? `#${number}` : `${item.ref.split('#')[0].split('/').pop()} #${number}`;
}

/** A round face (avatar, or coloured initials) with an optional status dot. size: 'small' | 'large'. */
function faceWidget(person, size) {
    const box = new St.Widget({layout_manager: new Clutter.BinLayout(), y_align: Clutter.ActorAlign.CENTER});
    const face = new St.Bin({style_class: `ghtray-face-${size}`});
    if (person.avatarPath) {
        face.set_style(`background-image: url("${GLib.filename_to_uri(person.avatarPath, null)}");`);
    } else {
        let hash = 0;
        for (const ch of person.login)
            hash = (hash * 31 + ch.charCodeAt(0)) >>> 0;
        face.set_style(`background-color: ${person.isUnassigned ? '#444441' : PALETTE[hash % PALETTE.length]};`);
        face.set_child(new St.Label({
            text: person.isUnassigned ? '?' : initials(person.login),
            style_class: 'ghtray-initials',
            x_align: Clutter.ActorAlign.CENTER,
            y_align: Clutter.ActorAlign.CENTER,
            x_expand: true,
            y_expand: true,
        }));
    }
    box.add_child(face);
    if (!person.isUnassigned) {
        box.add_child(new St.Widget({
            style_class: `ghtray-status-${size} ghtray-${person.status}`,
            x_expand: true,
            y_expand: true,
            x_align: Clutter.ActorAlign.END,
            y_align: Clutter.ActorAlign.END,
        }));
    }
    return box;
}

/** ● text ............ right */
function dotRow(state, text, right = null) {
    const row = new St.BoxLayout({style_class: 'ghtray-row', x_expand: true});
    row.add_child(new St.Widget({style_class: `ghtray-dot ghtray-${state}`, y_align: Clutter.ActorAlign.CENTER}));
    const main = label(text);
    main.x_expand = true;
    row.add_child(main);
    if (right)
        row.add_child(label(right, 'ghtray-muted'));
    return row;
}

// ---------------------------------------------------------------- the top-bar item

const GhTrayIndicator = GObject.registerClass(
class GhTrayIndicator extends PanelMenu.Button {
    _init(extension) {
        super._init(0.5, 'GhTray', false);
        this._ext = extension;
        this._snapshot = null;
        this._error = null;
        this._views = [];
        this._activeView = null;
        this._selected = null;

        this._panelBox = new St.BoxLayout({style_class: 'ghtray-panel', y_align: Clutter.ActorAlign.CENTER});
        this.add_child(this._panelBox);
        this.menu.box.add_style_class_name('ghtray-menu');
        this.menu.connect('open-state-changed', (_menu, open) => {
            if (open)
                this._renderMenu();
        });

        this._renderPanel();
        this._renderMenu();
    }

    /** One message from `ghtray watch`. */
    handle(msg) {
        if (msg.type === 'snapshot') {
            this._snapshot = msg.snapshot;
            this._views = msg.views ?? [];
            this._activeView = msg.activeView ?? null;
            const warnings = msg.snapshot.warnings ?? [];
            this._error = warnings.length === 0 ? null
                : warnings.length === 1 ? warnings[0] : `${warnings[0]} (+${warnings.length - 1} more)`;
        } else if (msg.type === 'error') {
            this._error = msg.message;
            if (msg.views)
                this._views = msg.views;
        } else if (msg.type === 'toast') {
            Main.notify(msg.title, msg.text ?? '');
            return;
        } else {
            return;
        }
        this._renderPanel();
        if (this.menu.isOpen)
            this._renderMenu();
    }

    _open(uri) {
        if (!uri)
            return;
        try {
            Gio.AppInfo.launch_default_for_uri(uri, global.create_app_launch_context(0, -1));
        } catch (e) {
            logError(e, 'GhTray: could not open link');
        }
        this.menu.close();
    }

    _link(child, uri) {
        const button = new St.Button({
            child,
            style_class: 'ghtray-link',
            x_expand: true,
            x_align: Clutter.ActorAlign.FILL,
            can_focus: true,
            reactive: uri !== null && uri !== undefined,
        });
        button.connect('clicked', () => this._open(uri));
        return button;
    }

    // ---- top bar

    _renderPanel() {
        this._panelBox.destroy_all_children();
        const s = this._snapshot;
        if (!s) {
            this._panelBox.add_child(label(this._error ? '!' : '…', 'ghtray-count'));
            this._panelBox.add_child(new St.Widget({
                style_class: `ghtray-ci ghtray-${this._error ? 'failure' : 'none'}`,
                y_align: Clutter.ActorAlign.CENTER,
            }));
            return;
        }

        const people = s.people.filter(p => !p.isUnassigned);
        let shown = people.filter(p => p.items.length > 0).slice(0, MAX_PANEL_FACES);
        if (shown.length === 0)
            shown = people.slice(0, MAX_PANEL_FACES);
        if (shown.length > 0) {
            const faces = new St.BoxLayout({style_class: 'ghtray-panel-faces', y_align: Clutter.ActorAlign.CENTER});
            for (const p of shown)
                faces.add_child(faceWidget(p, 'small'));
            this._panelBox.add_child(faces);
        }
        this._panelBox.add_child(label(String(s.activeCount), 'ghtray-count'));
        this._panelBox.add_child(new St.Widget({
            style_class: `ghtray-ci ghtray-${s.ci?.mainState ?? 'none'}`,
            y_align: Clutter.ActorAlign.CENTER,
        }));
    }

    // ---- dropdown

    _addBox(child, reactive = false) {
        const item = new PopupMenu.PopupBaseMenuItem({reactive, can_focus: reactive});
        item.add_child(child);
        this.menu.addMenuItem(item);
        return item;
    }

    _renderMenu() {
        this.menu.removeAll();
        const s = this._snapshot;

        // header
        const header = vbox('ghtray-header');
        header.add_child(label(s?.title ?? 'GhTray', 'ghtray-title'));
        if (s) {
            const time = new Date(s.fetchedAt).toLocaleTimeString([], {hour: '2-digit', minute: '2-digit'});
            header.add_child(label(
                `${s.contributors} contributor${s.contributors === 1 ? '' : 's'} · ${s.activePeople} active · updated ${time}`,
                'ghtray-muted'));
        } else if (!this._error) {
            header.add_child(label('Loading…', 'ghtray-muted'));
        }
        if (this._error) {
            const err = label(`⚠ ${this._error}`, 'ghtray-error');
            err.clutter_text.line_wrap = true;
            err.clutter_text.ellipsize = Pango.EllipsizeMode.NONE;
            header.add_child(err);
        }
        this._addBox(header);

        if (s)
            this._renderPeople(s);
        if (s?.reviews?.length)
            this._renderReviews(s);
        if (s?.ci)
            this._renderCi(s.ci);
        this._renderActions(s);
    }

    _renderPeople(s) {
        const people = s.people.slice(0, MAX_MENU_FACES);
        if (people.length === 0) {
            this._addBox(label('Nobody has anything in progress.', 'ghtray-muted'));
            return;
        }
        if (!people.some(p => p.login === this._selected))
            this._selected = people[0].login;

        const column = vbox();
        const card = vbox('ghtray-card');
        const buttons = [];
        for (let i = 0; i < people.length; i += FACES_PER_ROW) {
            const row = new St.BoxLayout({style_class: 'ghtray-faces ghtray-row'});
            for (const p of people.slice(i, i + FACES_PER_ROW)) {
                const button = new St.Button({
                    child: faceWidget(p, 'large'),
                    style_class: 'ghtray-face-button',
                    can_focus: true,
                    track_hover: true,
                    accessible_name: p.login,
                });
                if (p.login === this._selected)
                    button.add_style_class_name('ghtray-selected');
                // hovering a face shows that person's card; clicking opens their main item
                button.connect('notify::hover', () => {
                    if (!button.hover || this._selected === p.login)
                        return;
                    this._selected = p.login;
                    for (const b of buttons)
                        b.remove_style_class_name('ghtray-selected');
                    button.add_style_class_name('ghtray-selected');
                    this._fillCard(card, p, s);
                });
                button.connect('clicked', () => this._open(
                    primaryItem(p)?.url ?? (p.isUnassigned ? s.boardUrl : `https://github.com/${p.login}`)));
                buttons.push(button);
                row.add_child(button);
            }
            column.add_child(row);
        }
        column.add_child(card);
        this._fillCard(card, people.find(p => p.login === this._selected), s);
        this._addBox(column);
    }

    _fillCard(card, p, s) {
        card.destroy_all_children();

        const head = new St.BoxLayout({style_class: 'ghtray-row', x_expand: true});
        const name = label(p.login, 'ghtray-name');
        name.x_expand = true;
        head.add_child(name);
        const status = p.isUnassigned ? 'idle' : p.status;
        head.add_child(label(p.isUnassigned ? 'Not assigned' : STATUS_TEXT[status], `ghtray-chip ghtray-chip-${status}`));
        card.add_child(head);

        const item = primaryItem(p);
        if (!item) {
            card.add_child(label('No item in progress', 'ghtray-muted'));
            card.add_child(label(p.lastActive ? `Last commit ${ago(p.lastActive)}` : 'No recent commits', 'ghtray-muted'));
            return;
        }

        // what they're working on: the title first
        const title = new St.Label({text: item.title, style_class: 'ghtray-item-title', x_expand: true});
        title.clutter_text.line_wrap = true;
        title.clutter_text.line_wrap_mode = Pango.WrapMode.WORD_CHAR;
        card.add_child(this._link(title, item.url ?? s.boardUrl));

        const kind = {pullRequest: 'pull request', draft: 'board draft'}[item.kind] ?? 'issue';
        const where = item.kind === 'draft' ? kind : `${shortRef(item, s)} · ${kind}`;
        card.add_child(label(`${where} · updated ${ago(item.updatedAt)}`, 'ghtray-muted'));

        if (item.pr) {
            const pr = item.pr;
            const text = item.kind === 'pullRequest'
                ? `${pr.isDraft ? 'Draft · ' : ''}${capitalise(pr.checks.text)}`
                : `PR #${pr.number}${pr.isDraft ? ' (draft)' : ''} · ${pr.checks.text}`;
            card.add_child(this._link(dotRow(pr.checks.state, text), pr.url));
        }

        const others = p.items.filter(i => i !== item)
            .sort((a, b) => new Date(b.updatedAt) - new Date(a.updatedAt));
        if (others.length > 0) {
            card.add_child(label('Also working on', 'ghtray-muted'));
            for (const o of others.slice(0, MAX_CARD_EXTRAS))
                card.add_child(this._link(dotRow(o.status, o.title, shortRef(o, s).split(' ').pop()), o.url ?? s.boardUrl));
            if (others.length > MAX_CARD_EXTRAS)
                card.add_child(label(`+${others.length - MAX_CARD_EXTRAS} more`, 'ghtray-muted'));
        }
    }

    _renderReviews(s) {
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        this._addBox(label(`Waiting for your review (${s.reviews.length})`, 'ghtray-section-title'));
        for (const r of s.reviews.slice(0, 4)) {
            const item = this._addBox(dotRow('inReview', `${r.repo}#${r.number}  ${r.title}`, r.author ?? null), true);
            item.connect('activate', () => this._open(r.url));
        }
    }

    _renderCi(ci) {
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        const head = new St.BoxLayout({style_class: 'ghtray-row', x_expand: true});
        const title = label('CI/CD', 'ghtray-section-title');
        title.x_expand = true;
        head.add_child(title);
        head.add_child(label(`${ci.defaultBranch} ${CI_TEXT[ci.mainState] ?? ''}`, `ghtray-chip ghtray-chip-${ci.mainState}`));
        this._addBox(head, true).connect('activate', () => this._open(ci.actionsUrl));

        if (ci.currentBranch) {
            const run = ci.currentBranchRun;
            const right = !run ? 'no runs' : run.running ? 'running' : run.state === 'failure' ? 'failed' : ago(run.when);
            this._addBox(dotRow(run?.state ?? 'none', `your branch · ${ci.currentBranch}`, right), true)
                .connect('activate', () => this._open(run?.url ?? ci.actionsUrl));
        }
        for (const run of (ci.runs ?? []).slice(0, 4)) {
            let right;
            if (run.running)
                right = 'running';
            else if (run.state === 'failure')
                right = `failed · ${run.actor ?? ''}`;
            else
                right = ago(run.when) + (run.durationSeconds ? ` · ${Math.floor(run.durationSeconds / 60)}m${String(Math.round(run.durationSeconds % 60)).padStart(2, '0')}s` : '');
            this._addBox(dotRow(run.state, `${run.branch} · ${run.name}`, right), true)
                .connect('activate', () => this._open(run.url));
        }
        if (ci.deploy) {
            const d = ci.deploy;
            const behind = d.behind === null || d.behind === undefined ? ''
                : d.behind === 0 ? 'up to date' : `${d.behind} commit${d.behind === 1 ? '' : 's'} behind`;
            this._addBox(dotRow('none', `${d.environment} ${d.sha} · ${ago(d.when)}`, behind), true)
                .connect('activate', () => this._open(d.url));
        }
    }

    _renderActions(s) {
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());

        if (this._views.length > 1) {
            const sub = new PopupMenu.PopupSubMenuMenuItem(`View: ${this._activeView ?? this._views[0]}`);
            for (const name of this._views) {
                const item = new PopupMenu.PopupMenuItem(name);
                if (name === (this._activeView ?? this._views[0]))
                    item.setOrnament(PopupMenu.Ornament.CHECK ?? PopupMenu.Ornament.DOT);
                item.connect('activate', () => {
                    this._snapshot = null; // don't keep showing the other view's faces while loading
                    this._activeView = name;
                    this._renderPanel();
                    this._ext.send(`view ${name}`);
                });
                sub.menu.addMenuItem(item);
            }
            this.menu.addMenuItem(sub);
        }

        this.menu.addAction('Refresh now', () => this._ext.send('refresh'));
        if (s?.boardUrl) {
            this.menu.addAction(s.boardUrl.includes('/projects/') ? 'Open project in browser' : 'Open repository in browser',
                () => this._open(s.boardUrl));
        }
        this.menu.addAction('Settings', () => this._ext.openPreferences());
    }
});

// ---------------------------------------------------------------- extension: owns the helper process

export default class GhTrayExtension extends Extension {
    enable() {
        this._stopping = false;
        this._restartId = 0;
        this._indicator = new GhTrayIndicator(this);
        Main.panel.addToStatusArea(this.uuid, this._indicator, 0, 'right');
        this._startHelper();
    }

    disable() {
        this._stopping = true;
        if (this._restartId) {
            GLib.source_remove(this._restartId);
            this._restartId = 0;
        }
        this._cancellable?.cancel();
        this._cancellable = null;
        try {
            this._stdin?.close(null); // the helper exits when its stdin closes
        } catch (e) {
            // already closed
        }
        this._proc?.force_exit();
        this._proc = null;
        this._stdin = null;
        this._stdout = null;
        this._indicator?.destroy();
        this._indicator = null;
    }

    /** Send a command to the running helper: "refresh" or "view NAME". */
    send(command) {
        if (!this._stdin)
            return;
        try {
            this._stdin.write_all(new TextEncoder().encode(`${command}\n`), null);
            this._stdin.flush(null);
        } catch (e) {
            logError(e, 'GhTray: could not talk to the helper');
        }
    }

    _startHelper() {
        const path = helperPath(this.path);
        if (!path) {
            this._indicator.handle({type: 'error', message: 'The ghtray helper is missing. Run scripts/install-gnome.sh from the project.'});
            return;
        }
        try {
            this._proc = Gio.Subprocess.new([path, 'watch'],
                Gio.SubprocessFlags.STDIN_PIPE | Gio.SubprocessFlags.STDOUT_PIPE | Gio.SubprocessFlags.STDERR_SILENCE);
        } catch (e) {
            this._indicator.handle({type: 'error', message: `Could not start the ghtray helper: ${e.message}`});
            return;
        }
        this._stdin = this._proc.get_stdin_pipe();
        this._stdout = new Gio.DataInputStream({base_stream: this._proc.get_stdout_pipe(), close_base_stream: true});
        this._cancellable = new Gio.Cancellable();
        this._readLine(this._stdout, this._cancellable);

        const proc = this._proc;
        proc.wait_async(null, (p, res) => {
            try {
                p.wait_finish(res);
            } catch (e) {
                // ignore: handled below
            }
            if (this._stopping || proc !== this._proc)
                return;
            this._proc = null;
            this._stdin = null;
            this._indicator?.handle({type: 'error', message: 'The ghtray helper stopped. Restarting in a few seconds…'});
            this._restartId = GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, RESTART_DELAY_SECONDS, () => {
                this._restartId = 0;
                this._startHelper();
                return GLib.SOURCE_REMOVE;
            });
        });
    }

    _readLine(stream, cancellable) {
        stream.read_line_async(GLib.PRIORITY_DEFAULT, cancellable, (s, res) => {
            let line;
            try {
                [line] = s.read_line_finish_utf8(res);
            } catch (e) {
                if (!e.matches?.(Gio.IOErrorEnum, Gio.IOErrorEnum.CANCELLED))
                    logError(e, 'GhTray: reading from the helper');
                return;
            }
            if (line === null)
                return; // the helper closed its output
            try {
                this._indicator?.handle(JSON.parse(line));
            } catch (e) {
                logError(e, 'GhTray: unexpected output from the helper');
            }
            this._readLine(s, cancellable);
        });
    }
}
