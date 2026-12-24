using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;

public sealed record ShareUnsettledMessage(PlaceElement Element) : MessageBase;
