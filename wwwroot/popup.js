'use strict';

/* Shared by every AirBar popup page. The host sends {type: "shown"} each time the popup opens;
   the page then replays the staggered entrance of its [data-enter] blocks. */

function replayEntrance() {
  const enteringBlocks = document.querySelectorAll('[data-enter]');
  enteringBlocks.forEach((enteringBlock, blockIndex) => enteringBlock.style.setProperty('--enter-index', String(blockIndex)));
  document.body.classList.remove('is-entering');
  void document.body.offsetWidth;
  document.body.classList.add('is-entering');
}
