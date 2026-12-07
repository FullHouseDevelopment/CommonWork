const { execFileSync } = require('node:child_process');

const generatedDirectories = /(?:^|\/)(?:obj|TestResults|node_modules|__pycache__|\.pytest_cache|\.mypy_cache|\.ruff_cache|\.venv)(?:\/|$)/i;
const generatedBinaries = /(?:^|\/)bin\/(?:Debug|Release)(?:\/|$)|\.(?:pyc|pyo|nupkg|snupkg|trx)$/i;

function findGeneratedFiles(paths, additional = [], allowed = []) {
    const prohibited = new Set(additional);
    const exceptions = new Set(allowed);
    return paths.filter(path => !exceptions.has(path) &&
        (prohibited.has(path) || generatedDirectories.test(path) || generatedBinaries.test(path)));
}

function readPaths(value = '') {
    return value.split(/\r?\n/).map(path => path.trim()).filter(Boolean);
}

if (require.main === module) {
    try {
        const paths = execFileSync('git', ['ls-files', '-z'], { encoding: 'utf8', maxBuffer: 32 * 1024 * 1024 }).split('\0').filter(Boolean);
        const violations = findGeneratedFiles(paths,
            readPaths(process.env['INPUT_ADDITIONAL-PATHS']),
            readPaths(process.env['INPUT_ALLOWED-PATHS']));
        if (violations.length) {
            console.error('Tracked generated files (remove from Git, add ignore rules, or document an exact exception):');
            for (const path of violations) console.error(JSON.stringify(path));
            process.exitCode = 1;
        } else {
            console.log('No tracked generated files matched the configured policy.');
        }
    } catch (error) {
        console.error('Generated-file policy could not inspect the Git index:', error.message);
        process.exitCode = 1;
    }
}

module.exports = { findGeneratedFiles };
