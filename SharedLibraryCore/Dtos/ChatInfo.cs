using System;
using System.Linq;
using static SharedLibraryCore.Server;

namespace SharedLibraryCore.Dtos
{
    public class ChatInfo
    {
        public int ClientId { get; set; }
        public string Message { get; set; }
        public DateTime Time { get; set; }
        public string Name { get; set; }
        /// <summary>
        /// What they were called before, if this is about them changing their name
        /// </summary>
        public string OldName { get; set; }
        /// <summary>
        /// The server of their network that they came from, if they connected by being moved
        /// </summary>
        public string MovedFrom { get; set; }
        /// <inheritdoc cref="MovedFrom"/>
        public string MovedTo { get; set; }
        public Game ServerGame { get; set; }
        public bool IsQuickMessage { get; set; }
        public bool IsHidden { get; set; }
        public string HiddenMessage => string.Concat(Enumerable.Repeat('●', Message?.Length ?? 0));
    }
}