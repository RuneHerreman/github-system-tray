// GhTray preferences (GNOME 45+, libadwaita 1.4+). Same model as the Windows settings window:
// views = one GitHub CLI account + an optional board (with its active columns) + repositories.
// Everything is read and written through the ghtray helper, so both platforms share config.json rules.

import Adw from 'gi://Adw';
import Gtk from 'gi://Gtk';
import Gio from 'gi://Gio';
import GLib from 'gi://GLib';

import {ExtensionPreferences} from 'resource:///org/gnome/Shell/Extensions/js/extensions/prefs.js';

import {helperPath, runJson} from './helper.js';

const NO_BOARD = '(no board)';

function sameProject(a, b) {
    return a && b && a.owner.toLowerCase() === b.owner.toLowerCase() && a.number === b.number;
}

export default class GhTrayPreferences extends ExtensionPreferences {
    fillPreferencesWindow(window) {
        window.set_default_size(680, 780);
        const helper = helperPath(this.path);

        const page = new Adw.PreferencesPage({title: 'GhTray', icon_name: 'preferences-system-symbolic'});
        window.add(page);

        if (!helper) {
            const missing = new Adw.PreferencesGroup({
                title: 'Helper missing',
                description: 'The ghtray helper was not found next to the extension or on PATH. Run scripts/install-gnome.sh from the project, then open these settings again.',
            });
            page.add(missing);
            return;
        }

        const state = {config: null, logins: []};

        const viewsGroup = new Adw.PreferencesGroup({
            title: 'Views',
            description: 'A view is one account, an optional project board and some repositories. Switch views from the top-bar menu.',
        });
        const addButton = new Gtk.Button({
            icon_name: 'list-add-symbolic',
            valign: Gtk.Align.CENTER,
            tooltip_text: 'Add view',
            css_classes: ['flat'],
        });
        viewsGroup.set_header_suffix(addButton);
        page.add(viewsGroup);

        const generalGroup = new Adw.PreferencesGroup({title: 'General'});
        page.add(generalGroup);

        let viewRows = [];
        let generalBuilt = false;

        const toast = text => window.add_toast(new Adw.Toast({title: text}));

        const save = async () => {
            const payload = JSON.stringify({
                views: state.config.views,
                notifications: state.config.notifications,
                pollMinutes: state.config.pollMinutes,
            });
            await runJson(helper, ['config', 'save'], payload);
        };

        const uniqueName = (name, except) => {
            let candidate = name;
            for (let i = 2; state.config.views.some(v => v !== except && v.name.toLowerCase() === candidate.toLowerCase()); i++)
                candidate = `${name} ${i}`;
            return candidate;
        };

        // ---------------------------------------------------------------- views list

        const renderViews = () => {
            for (const row of viewRows)
                viewsGroup.remove(row);
            viewRows = [];

            if (state.config.views.length === 0) {
                const empty = new Adw.ActionRow({title: 'No views yet', subtitle: 'Add one with the + button.'});
                viewsGroup.add(empty);
                viewRows.push(empty);
                return;
            }

            for (const view of state.config.views) {
                const repoCount = view.repos?.names?.length ?? 0;
                const parts = [
                    view.account ?? 'default account',
                    view.project ? `${view.project.owner} #${view.project.number}` : 'no board',
                    `${repoCount} repositor${repoCount === 1 ? 'y' : 'ies'}`,
                ];
                const row = new Adw.ActionRow({title: view.name, subtitle: parts.join(' · '), use_markup: false});

                const edit = new Gtk.Button({icon_name: 'document-edit-symbolic', valign: Gtk.Align.CENTER, css_classes: ['flat'], tooltip_text: 'Edit'});
                edit.connect('clicked', () => openEditor(view, false));
                const remove = new Gtk.Button({icon_name: 'user-trash-symbolic', valign: Gtk.Align.CENTER, css_classes: ['flat'], tooltip_text: 'Remove'});
                remove.connect('clicked', () => confirmRemove(view));
                row.add_suffix(edit);
                row.add_suffix(remove);
                row.set_activatable_widget(edit);

                viewsGroup.add(row);
                viewRows.push(row);
            }
        };

        const confirmRemove = view => {
            const dialog = new Adw.MessageDialog({
                transient_for: window,
                heading: `Remove “${view.name}”?`,
                body: 'This only removes the view from GhTray. Nothing changes on GitHub.',
            });
            dialog.add_response('cancel', 'Cancel');
            dialog.add_response('remove', 'Remove');
            dialog.set_response_appearance('remove', Adw.ResponseAppearance.DESTRUCTIVE);
            dialog.connect('response', async (_d, response) => {
                if (response !== 'remove')
                    return;
                state.config.views = state.config.views.filter(v => v !== view);
                try {
                    await save();
                    renderViews();
                } catch (e) {
                    toast(e.message);
                }
            });
            dialog.present();
        };

        addButton.connect('clicked', () => {
            const active = state.logins.find(l => l.active)?.login ?? state.logins[0]?.login ?? null;
            openEditor({name: uniqueName('New view'), account: active, project: null, repos: null, ci: {enabled: true, deployEnvironment: 'production'}}, true);
        });

        // ---------------------------------------------------------------- general

        const renderGeneral = () => {
            if (generalBuilt)
                return;
            generalBuilt = true;
            const n = state.config.notifications;

            const mainRow = new Adw.SwitchRow({title: 'Notify when the default branch fails', active: n.mainFailed ?? true});
            mainRow.connect('notify::active', () => {
                n.mainFailed = mainRow.active;
                save().catch(e => toast(e.message));
            });
            const reviewRow = new Adw.SwitchRow({title: 'Notify when my review is requested', active: n.reviewRequested ?? true});
            reviewRow.connect('notify::active', () => {
                n.reviewRequested = reviewRow.active;
                save().catch(e => toast(e.message));
            });
            const pollRow = new Adw.SpinRow({
                title: 'Full refresh every',
                subtitle: 'Minutes. Changes on GitHub are also picked up within about 15 seconds.',
                adjustment: new Gtk.Adjustment({lower: 1, upper: 120, step_increment: 1, page_increment: 5, value: state.config.pollMinutes ?? 3}),
            });
            pollRow.connect('notify::value', () => {
                state.config.pollMinutes = Math.round(pollRow.value);
                save().catch(e => toast(e.message));
            });
            const fileRow = new Adw.ActionRow({title: 'Config file', subtitle: state.config.path, use_markup: false});
            const openFile = new Gtk.Button({icon_name: 'document-open-symbolic', valign: Gtk.Align.CENTER, css_classes: ['flat'], tooltip_text: 'Open'});
            openFile.connect('clicked', () => {
                try {
                    Gio.AppInfo.launch_default_for_uri(GLib.filename_to_uri(state.config.path, null), null);
                } catch (e) {
                    toast(e.message);
                }
            });
            fileRow.add_suffix(openFile);

            generalGroup.add(mainRow);
            generalGroup.add(reviewRow);
            generalGroup.add(pollRow);
            generalGroup.add(fileRow);
        };

        // ---------------------------------------------------------------- view editor (sub-page)

        const openEditor = (view, isNew) => {
            const draft = JSON.parse(JSON.stringify(view));
            let checked = [...(draft.repos?.names ?? [])]; // in check order: the first gets CI
            let projects = [];
            let repos = [];
            let columnRows = [];
            let repoRows = [];
            let loadedColumns = null;
            let suppress = false;

            const toolbar = new Adw.ToolbarView();
            const header = new Adw.HeaderBar();
            const saveButton = new Gtk.Button({label: 'Save', css_classes: ['suggested-action']});
            header.pack_end(saveButton);
            toolbar.add_top_bar(header);
            const editor = new Adw.PreferencesPage();
            toolbar.set_content(editor);
            const navPage = new Adw.NavigationPage({title: isNew ? 'New view' : view.name, child: toolbar});

            // basics
            const basics = new Adw.PreferencesGroup({title: 'View'});
            const nameRow = new Adw.EntryRow({title: 'Name', text: draft.name ?? ''});
            const logins = state.logins.map(l => l.login);
            if (draft.account && !logins.includes(draft.account))
                logins.push(draft.account); // configured but not logged in: keep it visible
            const accountRow = new Adw.ComboRow({
                title: 'Account',
                subtitle: 'GitHub CLI login used for this view',
                model: Gtk.StringList.new(logins),
            });
            const startAccount = Math.max(0, logins.indexOf(draft.account ?? state.logins.find(l => l.active)?.login));
            accountRow.set_selected(startAccount);
            const deployRow = new Adw.EntryRow({title: 'Deploy environment (empty to hide)', text: draft.ci?.deployEnvironment ?? 'production'});
            basics.add(nameRow);
            basics.add(accountRow);
            basics.add(deployRow);
            editor.add(basics);

            // board
            const boardGroup = new Adw.PreferencesGroup({title: 'Project board'});
            const boardRow = new Adw.ComboRow({title: 'Board', model: Gtk.StringList.new([NO_BOARD])});
            boardGroup.add(boardRow);
            editor.add(boardGroup);

            const columnsGroup = new Adw.PreferencesGroup({title: 'Active columns', description: 'Items in these columns count as active.'});
            columnsGroup.set_visible(false);
            editor.add(columnsGroup);

            // repositories
            const reposGroup = new Adw.PreferencesGroup({title: 'Repositories', description: 'The first repository you turn on gets the CI/CD section.'});
            const filter = new Gtk.SearchEntry({placeholder_text: 'Filter', valign: Gtk.Align.CENTER});
            reposGroup.set_header_suffix(filter);
            const manualRow = new Adw.EntryRow({title: 'Add owner/name (not in the list)', show_apply_button: true});
            reposGroup.add(manualRow);
            editor.add(reposGroup);

            const selectedLogin = () => logins[accountRow.get_selected()] ?? null;

            const applyFilter = () => {
                const q = filter.get_text().trim().toLowerCase();
                for (const row of repoRows)
                    row.set_visible(q.length === 0 || row.get_title().toLowerCase().includes(q));
            };

            const updateHint = () => {
                reposGroup.set_description(checked.length === 0
                    ? 'The first repository you turn on gets the CI/CD section.'
                    : `${checked.length} on. CI/CD shows for ${checked[0]}.`);
            };

            const renderRepos = () => {
                for (const row of repoRows)
                    reposGroup.remove(row);
                repoRows = [];
                const lower = checked.map(c => c.toLowerCase());
                const all = [...checked, ...repos.filter(r => !lower.includes(r.toLowerCase()))];
                for (const name of all) {
                    const row = new Adw.SwitchRow({title: name, active: lower.includes(name.toLowerCase()), use_markup: false});
                    row.connect('notify::active', () => {
                        if (row.active) {
                            if (!checked.some(c => c.toLowerCase() === name.toLowerCase()))
                                checked.push(name);
                        } else {
                            checked = checked.filter(c => c.toLowerCase() !== name.toLowerCase());
                        }
                        updateHint();
                    });
                    reposGroup.add(row);
                    repoRows.push(row);
                }
                applyFilter();
                updateHint();
            };

            const loadColumns = async () => {
                for (const row of columnRows)
                    columnsGroup.remove(row);
                columnRows = [];
                loadedColumns = null;
                const i = boardRow.get_selected();
                const p = i > 0 ? projects[i - 1] : null;
                columnsGroup.set_visible(p !== null);
                if (!p)
                    return;
                const same = sameProject(draft.project, p);
                const field = same ? draft.project.statusField ?? 'Status' : 'Status';
                columnsGroup.set_description('Loading the board’s columns…');
                try {
                    const cols = await runJson(helper, ['columns', '--account', selectedLogin(), '--owner-type', p.ownerType,
                        '--owner', p.owner, '--number', String(p.number), '--field', field]) ?? [];
                    if (boardRow.get_selected() !== i)
                        return; // the selection changed meanwhile
                    for (const c of cols) {
                        const on = same
                            ? (draft.project.activeStatuses ?? []).some(x => x.toLowerCase() === c.toLowerCase())
                            : /progress|review|block/i.test(c);
                        const row = new Adw.SwitchRow({title: c, active: on, use_markup: false});
                        columnsGroup.add(row);
                        columnRows.push(row);
                    }
                    loadedColumns = cols;
                    columnsGroup.set_description(cols.length > 0
                        ? 'Items in these columns count as active.'
                        : `The board has no single-select “${field}” field.`);
                } catch (e) {
                    columnsGroup.set_description(`Couldn't read the board's columns: ${e.message}`);
                }
            };

            const loadCatalog = async () => {
                const login = selectedLogin();
                if (!login) {
                    boardGroup.set_description('No GitHub CLI accounts. Run: gh auth login -s read:project,read:org');
                    return;
                }
                boardGroup.set_description(`Loading boards and repositories for ${login}…`);
                try {
                    const [p, r] = await Promise.all([
                        runJson(helper, ['projects', '--account', login]),
                        runJson(helper, ['repos', '--account', login]),
                    ]);
                    projects = p?.projects ?? [];
                    repos = r ?? [];
                    boardGroup.set_description(p?.note ?? `${projects.length} boards and ${repos.length} repositories available to ${login}.`);
                } catch (e) {
                    projects = [];
                    repos = [];
                    boardGroup.set_description(e.message);
                }
                if (draft.project && !projects.some(p => sameProject(draft.project, p))) {
                    // configured but not visible to this account: keep it selectable
                    projects.push({ownerType: draft.project.ownerType, owner: draft.project.owner, number: draft.project.number, title: `${draft.project.owner} board`, closed: false});
                }
                const labels = [NO_BOARD, ...projects.map(p => `${p.title}  (${p.owner} #${p.number})${p.closed ? '  [closed]' : ''}`)];
                suppress = true;
                boardRow.set_model(Gtk.StringList.new(labels));
                const index = draft.project ? 1 + projects.findIndex(p => sameProject(draft.project, p)) : 0;
                boardRow.set_selected(Math.max(0, index));
                suppress = false;
                renderRepos();
                await loadColumns();
            };

            accountRow.connect('notify::selected', () => {
                draft.account = selectedLogin();
                loadCatalog();
            });
            boardRow.connect('notify::selected', () => {
                if (!suppress)
                    loadColumns();
            });
            filter.connect('search-changed', applyFilter);
            manualRow.connect('apply', () => {
                let n = manualRow.get_text().trim().replace(/\/+$/, '');
                n = n.replace(/^https:\/\/github\.com\//i, '');
                if (!/^[^/\s]+\/[^/\s]+$/.test(n)) {
                    toast('Type a repository as owner/name.');
                    return;
                }
                if (!checked.some(c => c.toLowerCase() === n.toLowerCase()))
                    checked.push(n);
                manualRow.set_text('');
                renderRepos();
            });

            saveButton.connect('clicked', async () => {
                const i = boardRow.get_selected();
                const p = i > 0 ? projects[i - 1] : null;
                if (!p && checked.length === 0) {
                    toast('Pick a board or at least one repository.');
                    return;
                }
                let project = null;
                if (p) {
                    const same = sameProject(draft.project, p);
                    const active = loadedColumns
                        ? columnRows.filter(r => r.active).map(r => r.get_title())
                        : same ? draft.project.activeStatuses ?? [] : [];
                    if (active.length === 0) {
                        toast('Turn on at least one active column.');
                        return;
                    }
                    project = {
                        ownerType: p.ownerType,
                        owner: p.owner,
                        number: p.number,
                        statusField: same ? draft.project.statusField ?? 'Status' : 'Status',
                        activeStatuses: active,
                        includeDrafts: same ? draft.project.includeDrafts ?? true : true,
                    };
                }
                const fallbackName = p ? p.title : checked[0];
                const name = uniqueName(nameRow.get_text().trim() || fallbackName, view);
                const updated = {
                    name,
                    account: selectedLogin(),
                    project,
                    repos: checked.length > 0 ? {...(draft.repos ?? {}), names: [...checked]} : null,
                    ci: {...(draft.ci ?? {enabled: true}), deployEnvironment: deployRow.get_text().trim()},
                };
                const wasActive = !isNew && state.config.activeView === view.name;
                if (isNew)
                    state.config.views.push(updated);
                else
                    state.config.views[state.config.views.indexOf(view)] = updated;
                try {
                    await save();
                    if (isNew || wasActive) {
                        // show the view you just made or renamed
                        await runJson(helper, ['view', name]);
                        state.config.activeView = name;
                    }
                    window.pop_subpage();
                    renderViews();
                    toast('Saved');
                } catch (e) {
                    toast(e.message);
                }
            });

            window.push_subpage(navPage);
            loadCatalog();
        };

        // ---------------------------------------------------------------- load

        (async () => {
            try {
                state.config = await runJson(helper, ['config', 'show']);
                state.config.views ??= [];
                state.config.notifications ??= {mainFailed: true, reviewRequested: true};
                state.logins = await runJson(helper, ['logins']) ?? [];
            } catch (e) {
                viewsGroup.set_description(`Could not read the settings: ${e.message}`);
                return;
            }
            if (state.logins.length === 0)
                viewsGroup.set_description('No GitHub CLI accounts found. Run: gh auth login -s read:project,read:org');
            renderViews();
            renderGeneral();
        })();
    }
}
