// Shared by extension.js (inside GNOME Shell) and prefs.js (in the preferences process):
// finding the ghtray helper and running its one-shot commands.

import Gio from 'gi://Gio';
import GLib from 'gi://GLib';

Gio._promisify(Gio.Subprocess.prototype, 'communicate_utf8_async');

/** The bundled helper (<extension>/bin/ghtray), else one on PATH. Null if neither exists. */
export function helperPath(extensionDir) {
    const bundled = GLib.build_filenamev([extensionDir, 'bin', 'ghtray']);
    if (GLib.file_test(bundled, GLib.FileTest.IS_EXECUTABLE))
        return bundled;
    return GLib.find_program_in_path('ghtray');
}

/** Runs `ghtray <args>`, optionally feeding `input` on stdin, and parses its JSON output. */
export async function runJson(helper, args, input = null) {
    let flags = Gio.SubprocessFlags.STDOUT_PIPE | Gio.SubprocessFlags.STDERR_PIPE;
    if (input !== null)
        flags |= Gio.SubprocessFlags.STDIN_PIPE;
    const proc = Gio.Subprocess.new([helper, ...args], flags);
    const [stdout, stderr] = await proc.communicate_utf8_async(input, null);

    const text = (stdout ?? '').trim();
    let data = null;
    if (text.length > 0) {
        try {
            data = JSON.parse(text);
        } catch (e) {
            throw new Error(`ghtray ${args[0]}: unexpected output`);
        }
    }
    if (data && !Array.isArray(data) && data.type === 'error')
        throw new Error(data.message);
    if (!proc.get_successful() && data === null)
        throw new Error((stderr ?? '').trim() || `ghtray ${args[0]} failed`);
    return data;
}

/** "3m ago", "2h ago", "yesterday", "4d ago". */
export function ago(iso) {
    if (!iso)
        return '';
    const minutes = (Date.now() - new Date(iso).getTime()) / 60000;
    if (minutes < 1)
        return 'just now';
    if (minutes < 60)
        return `${Math.floor(minutes)}m ago`;
    if (minutes < 60 * 24)
        return `${Math.floor(minutes / 60)}h ago`;
    if (minutes < 60 * 48)
        return 'yesterday';
    return `${Math.floor(minutes / 1440)}d ago`;
}
