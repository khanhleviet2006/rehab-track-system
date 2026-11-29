const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

test('embedded game starts from live sample, resets partial rep and pauses on loss', () => {
    let now = 100;
    const window = {
        chrome: { webview: { addEventListener() {} } },
        addEventListener() {}
    };
    const sandbox = { window, performance: { now: () => now }, console: { log() {} } };
    const gameScript = fs.readFileSync(path.join(__dirname, '../../game/game_dynamic.js'), 'utf8');
    vm.runInNewContext(gameScript + '\nwindow.GameClass = Game;', sandbox);
    const game = Object.create(window.GameClass.prototype);
    game.state = 'playing';
    game.isPaused = true;
    game.metrics = { _phase: 'extending', _peakThisFlex: 100 };
    const angles = [];
    game.receiveAngle = angle => angles.push(angle);
    window.gameInstance = game;
    window.rehabLiveAngle(NaN, false);
    assert.deepEqual(angles, []);
    window.rehabLiveAngle(38.52, true);
    assert.equal(game.isPaused, false);
    assert.equal(game.metrics._phase, 'waiting');
    assert.deepEqual(angles, [38.52]);
    window.pauseGame();
    assert.equal(game.isPaused, true);
    now += 100;
    window.rehabLiveAngle(42, true);
    game.metrics._phase = 'extending';
    now += 751;
    game._update();
    assert.equal(game.isPaused, true);
    window.rehabLiveAngle(50, false);
    assert.equal(game.metrics._phase, 'waiting');
    game._handleKey({ key: 'ArrowUp' });
    assert.deepEqual(angles, [38.52, 42, 50]);
});
