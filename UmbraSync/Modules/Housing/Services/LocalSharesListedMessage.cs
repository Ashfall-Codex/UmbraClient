using UmbraSync.Services.Mediator;

namespace UmbraSync.Modules.Housing.Services;

public record LocalSharesListedMessage(PlaceElement Element) : MessageBase;
