// SHARED_CODE: the conformance tests in this project exercise the one implementation that server and
// desktop both use now, so the shared types are imported for the whole test assembly.
global using ConexyAI.Shared;
// HUB_PROTOCOL: generated wire names (HubEvents/HubMethods/HubProtocol) come from
// protocol/hub-events.json; tests assert and use the same constants as production code.
global using ConexyAI.Shared.Protocol;
