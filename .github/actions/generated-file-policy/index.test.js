const test = require('node:test');
const assert = require('node:assert/strict');
const { findGeneratedFiles } = require('./index');

test('detects tracked build/cache outputs but preserves source and lockfiles', () => {
    const paths = ['app/obj/a.cs', 'client/node_modules/a.js', 'test/__pycache__/a.pyc', 'app/bin/Release/a.dll', 'src/main.cs', 'package-lock.json', 'scripts/bin/run'];
    assert.deepEqual(findGeneratedFiles(paths), paths.slice(0, 4));
});

test('accepts repository-specific generated paths and exact exceptions', () => {
    assert.deepEqual(findGeneratedFiles(['client/dev-bundle.js', 'fixtures/obj/sample.txt', 'fixtures/obj/other.txt'],
        ['client/dev-bundle.js'], ['fixtures/obj/sample.txt']),
        ['client/dev-bundle.js', 'fixtures/obj/other.txt']);
});
