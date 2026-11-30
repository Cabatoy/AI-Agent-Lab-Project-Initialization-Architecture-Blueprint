import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';

const guard = fileURLToPath(new URL('./merge-snapshot-guard.sh', import.meta.url));

test('merge snapshot must match both live same-repository refs and exactly two parents', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'hic-merge-snapshot-'));
  const repo = path.join(dir, 'repo');
  const remote = path.join(dir, 'remote.git');
  const env = {
    ...process.env,
    GIT_AUTHOR_NAME: 'Synthetic Test',
    GIT_AUTHOR_EMAIL: 'test@example.invalid',
    GIT_COMMITTER_NAME: 'Synthetic Test',
    GIT_COMMITTER_EMAIL: 'test@example.invalid',
  };
  const git = (cwd, ...args) => execFileSync('git', args, { cwd, env, encoding: 'utf8' }).trim();
  try {
    git(dir, 'init', '-q', '--bare', remote);
    git(dir, 'init', '-q', repo);
    git(repo, 'remote', 'add', 'origin', remote);
    const tree = git(repo, 'mktree');
    const base = git(repo, 'commit-tree', tree, '-m', 'base');
    const head = git(repo, 'commit-tree', tree, '-p', base, '-m', 'head');
    const merge = git(repo, 'commit-tree', tree, '-p', base, '-p', head, '-m', 'merge');
    const third = git(repo, 'commit-tree', tree, '-p', base, '-m', 'third');
    const extra = git(repo, 'commit-tree', tree, '-p', base, '-p', head, '-p', third, '-m', 'extra');
    git(repo, 'update-ref', 'refs/heads/base', base);
    git(repo, 'update-ref', 'refs/heads/head', head);
    git(repo, 'push', '-q', 'origin', 'refs/heads/base', 'refs/heads/head');
    git(repo, 'checkout', '-q', '--detach', merge);
    const input = {
      ...env,
      GITHUB_REPOSITORY: 'owner/repo',
      HEAD_REPOSITORY: 'owner/repo',
      BASE_REF: 'base',
      HEAD_REF: 'head',
      EVENT_HEAD_SHA: head,
      GITHUB_SHA: merge,
    };
    const run = (overrides = {}) => spawnSync('bash', ['-s'], {
      cwd: repo, env: { ...input, ...overrides }, input: readFileSync(guard, 'utf8'),
      encoding: 'utf8', timeout: 30000,
    });
    const expect = (result, code, label) => {
      assert.equal(result.status, code, `${label}: ${result.stderr}\n${result.stdout}`);
    };
    expect(run(), 0, 'current merge');
    expect(run({ HEAD_REPOSITORY: 'fork/repo' }), 1, 'fork');
    expect(run({ EVENT_HEAD_SHA: base }), 1, 'stale event head');
    expect(run({ GITHUB_SHA: head }), 1, 'wrong checkout SHA');
    expect(run({ BASE_REF: 'missing' }), 1, 'missing base ref');
    git(repo, `--git-dir=${remote}`, 'update-ref', 'refs/heads/base', head);
    expect(run(), 1, 'stale base');
    git(repo, `--git-dir=${remote}`, 'update-ref', 'refs/heads/base', base);
    git(repo, `--git-dir=${remote}`, 'update-ref', 'refs/heads/head', base);
    expect(run(), 1, 'stale head');
    git(repo, `--git-dir=${remote}`, 'update-ref', 'refs/heads/head', head);
    git(repo, 'checkout', '-q', '--detach', head);
    expect(run({ GITHUB_SHA: head }), 1, 'one parent');
    git(repo, 'checkout', '-q', '--detach', extra);
    expect(run({ GITHUB_SHA: extra }), 1, 'three parents');
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
