// Lets a web page play on an Endless Online server. A page can't open a TCP connection, so it opens a WebSocket here, and the relay
// carries the bytes to the server and back. It only leads to the servers in servers.txt.
using EndlessRelay;

var app = RelayApp.Create(args);
await app.RunAsync();
