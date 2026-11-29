// SHARED_CODE: the patch/timeout helpers moved to ConexyAI.Shared; the server still calls them by the
// same type names. A global using keeps every existing call site (including files owned by other
// changes) compiling without touching them.
global using ConexyAI.Shared;
