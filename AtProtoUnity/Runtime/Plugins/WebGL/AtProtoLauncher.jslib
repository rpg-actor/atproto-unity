mergeInto(LibraryManager.library, {
  AtProtoLauncher_TakeLaunchFragment: function () {
    var hash = window.location.hash.replace(/^#/, '');
    if (hash.indexOf('atmosphereLaunchToken=') < 0) {
      return 0;
    }
    var rest = hash.split('&').filter(function (pair) {
      return pair.indexOf('atmosphereLaunchToken=') !== 0 && pair.indexOf('atmosphereGame=') !== 0
        && pair.indexOf('atmosphereJoin=') !== 0;
    }).join('&');
    history.replaceState(history.state, '',
      window.location.pathname + window.location.search + (rest ? '#' + rest : ''));
    var size = lengthBytesUTF8(hash) + 1;
    var buffer = _malloc(size);
    stringToUTF8(hash, buffer, size);
    return buffer;
  },

  AtProtoLauncher_Open: function (urlPtr) {
    if (Module.atmosphereSocket) {
      Module.atmosphereSocket.close();
    }
    Module.atmosphereInbox = [];
    Module.atmosphereDatagrams = [];
    try {
      var socket = new WebSocket(UTF8ToString(urlPtr));
      socket.binaryType = 'arraybuffer';
      socket.onmessage = function (event) {
        if (Module.atmosphereSocket !== socket) {
          return;
        }
        if (typeof event.data === 'string') {
          Module.atmosphereInbox.push(event.data);
        } else if (Module.atmosphereDatagrams.length < 4096) {
          Module.atmosphereDatagrams.push(new Uint8Array(event.data));
        }
      };
      Module.atmosphereSocket = socket;
    } catch (error) {
      Module.atmosphereSocket = null;
    }
  },

  // 0 connecting, 1 open, 2 closed.
  AtProtoLauncher_State: function () {
    var socket = Module.atmosphereSocket;
    if (!socket) {
      return 2;
    }
    return socket.readyState === 0 ? 0 : socket.readyState === 1 ? 1 : 2;
  },

  AtProtoLauncher_Send: function (jsonPtr) {
    var socket = Module.atmosphereSocket;
    if (socket && socket.readyState === 1) {
      socket.send(UTF8ToString(jsonPtr));
    }
  },

  AtProtoLauncher_Take: function () {
    var inbox = Module.atmosphereInbox;
    if (!inbox || inbox.length === 0) {
      return 0;
    }
    var json = inbox.shift();
    var size = lengthBytesUTF8(json) + 1;
    var buffer = _malloc(size);
    stringToUTF8(json, buffer, size);
    return buffer;
  },

  AtProtoLauncher_SendBinary: function (framePtr, length) {
    var socket = Module.atmosphereSocket;
    if (socket && socket.readyState === 1) {
      socket.send(HEAPU8.slice(framePtr, framePtr + length));
    }
  },

  // The next datagram frame's length after copying it into the buffer, or -1 when there is none.
  AtProtoLauncher_TakeBinary: function (framePtr, capacity) {
    var datagrams = Module.atmosphereDatagrams;
    while (datagrams && datagrams.length > 0) {
      var frame = datagrams.shift();
      if (frame.length <= capacity) {
        HEAPU8.set(frame, framePtr);
        return frame.length;
      }
    }
    return -1;
  },

  AtProtoLauncher_Close: function () {
    var socket = Module.atmosphereSocket;
    Module.atmosphereSocket = null;
    Module.atmosphereInbox = [];
    Module.atmosphereDatagrams = [];
    if (socket) {
      socket.close();
    }
  }
});
