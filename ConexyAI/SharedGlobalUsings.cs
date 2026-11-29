// SHARED_CODE: the patch/timeout helpers moved to ConexyAI.Shared; the server still calls them by the
// same type names. A global using keeps every existing call site (including files owned by other
// changes) compiling without touching them.
global using ConexyAI.Shared;
// HUB_PROTOCOL: generated wire names (HubEvents/HubMethods/HubProtocol) come from
// protocol/hub-events.json. Imported globally so every call site uses the constants.
global using ConexyAI.Shared.Protocol;
