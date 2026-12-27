namespace Cinema.Application.Common.Exceptions;

public class IdempotencyConflictException(string message) : Exception(message);
