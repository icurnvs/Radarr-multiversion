using NzbDrone.Common.Messaging;

namespace NzbDrone.Core.Movies.Events;

// A profile or custom format edit can change the status of many movies at once.
public sealed record MovieVersionStatusChangedEvent(int? MovieId = null) : IEvent;
